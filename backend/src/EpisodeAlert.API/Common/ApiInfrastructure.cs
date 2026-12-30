using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Domain.Common;
using EpisodeAlert.Infrastructure.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Primitives;

namespace EpisodeAlert.API.Common;

public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public Guid? UserIdOrNull
    {
        get
        {
            var raw = accessor.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier)
                      ?? accessor.HttpContext?.User.FindFirstValue("sub");
            return Guid.TryParse(raw, out var id) ? id : null;
        }
    }

    public Guid UserId => UserIdOrNull ?? throw new UnauthorizedException("Authentication is required.");
    public bool IsAuthenticated => UserIdOrNull is not null;
}

/// <summary>Serializes and binds enums as snake_case strings (e.g. AiredConfirmed &lt;-&gt; "aired_confirmed").</summary>
public sealed class SnakeCaseEnumJsonConverterFactory : JsonConverterFactory
{
    private static readonly JsonStringEnumConverter Inner = new(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false);
    public override bool CanConvert(Type typeToConvert) => Inner.CanConvert(typeToConvert);
    public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        Inner.CreateConverter(typeToConvert, options);
}

public sealed class SnakeCaseEnumModelBinderProvider : IModelBinderProvider
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyDictionary<string, object>> EnumMaps = new();

    public IModelBinder? GetBinder(ModelBinderProviderContext context)
    {
        var type = Nullable.GetUnderlyingType(context.Metadata.ModelType) ?? context.Metadata.ModelType;
        return type.IsEnum ? new Binder(GetOrCreateMap(type)) : null;
    }

    private static IReadOnlyDictionary<string, object> GetOrCreateMap(Type enumType) =>
        EnumMaps.GetOrAdd(enumType, static t =>
        {
            var map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in Enum.GetNames(t))
            {
                var parsed = Enum.Parse(t, name);
                var snake = JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
                map[snake] = parsed;
                map.TryAdd(name, parsed);
            }
            return map;
        });

    private sealed class Binder(IReadOnlyDictionary<string, object> allowedValues) : IModelBinder
    {
        public Task BindModelAsync(ModelBindingContext ctx)
        {
            var valueProviderResult = ctx.ValueProvider.GetValue(ctx.ModelName);
            if (valueProviderResult == ValueProviderResult.None)
            {
                return Task.CompletedTask;
            }

            var val = valueProviderResult.FirstValue;
            if (string.IsNullOrWhiteSpace(val))
            {
                return Task.CompletedTask;
            }

            ctx.ModelState.SetModelValue(ctx.ModelName, valueProviderResult);

            var trimmed = val.Trim();
            if (allowedValues.TryGetValue(trimmed, out var parsed))
            {
                ctx.Result = ModelBindingResult.Success(parsed);
            }
            else
            {
                ctx.ModelState.TryAddModelError(ctx.ModelName, $"Invalid value '{val}'.");
            }
            return Task.CompletedTask;
        }
    }
}

/// <summary>Applies standard HTTP security headers to API responses idempotently.</summary>
public static class ApiSecurityHeaders
{
    public static void Apply(HttpResponse response, PathString requestPath)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        if (!requestPath.StartsWithSegments("/swagger"))
        {
            response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
        }
    }
}

/// <summary>Runs FluentValidation validators for every action argument before the action executes.</summary>
public sealed class ValidationActionFilter(IServiceProvider services) : IAsyncActionFilter
{
    private static readonly string[] InternalErrorMarkers =
    [
        "EpisodeAlert.",
        "System.",
        "Microsoft.",
        "`1",
        "`2",
        "LineNumber:",
        "BytePositionInLine:",
        "Path: $",
        "could not be converted to",
        "JSON deserialization for type",
        "invalid start of a",
        "does not contain any JSON tokens",
        "Unexpected end",
        "stack trace",
        "Exception",
    ];

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!context.ModelState.IsValid)
        {
            var errors = context.ModelState
                .Where(e => e.Value?.Errors.Count > 0)
                .GroupBy(e => NormalizeKey(e.Key), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.SelectMany(e => e.Value!.Errors)
                        .Select(SanitizeModelErrorMessage)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                    StringComparer.OrdinalIgnoreCase);
            throw new AppValidationException(errors);
        }

        foreach (var (_, arg) in context.ActionArguments)
        {
            if (arg is null) continue;
            var validatorType = typeof(IValidator<>).MakeGenericType(arg.GetType());
            if (services.GetService(validatorType) is not IValidator validator) continue;
            var result = await validator.ValidateAsync(new ValidationContext<object>(arg), context.HttpContext.RequestAborted);
            if (!result.IsValid)
            {
                var errors = result.Errors
                    .GroupBy(e => NormalizeKey(e.PropertyName), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => g.Select(e => e.ErrorMessage).Distinct(StringComparer.Ordinal).ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                throw new AppValidationException(errors);
            }
        }
        await next();
    }

    internal static string NormalizeKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "request";
        }

        var trimmed = name.Trim();
        if (trimmed == "$")
        {
            return "request";
        }

        if (trimmed.StartsWith("$.", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }
        else if (trimmed.StartsWith('$'))
        {
            trimmed = trimmed[1..];
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "request";
        }

        var segments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return "request";
        }

        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = ToCamelSegment(segments[i]);
        }

        return string.Join('.', segments);
    }

    internal static string SanitizeModelErrorMessage(ModelError error)
    {
        var raw = string.IsNullOrWhiteSpace(error.ErrorMessage)
            ? error.Exception?.Message
            : error.ErrorMessage;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Invalid value.";
        }

        if (error.Exception is not null || ContainsInternalDetail(raw))
        {
            return raw.Contains("missing required properties", StringComparison.OrdinalIgnoreCase)
                ? "Request payload is missing required fields."
                : "Invalid value.";
        }

        return raw;
    }

    private static bool ContainsInternalDetail(string message)
    {
        foreach (var marker in InternalErrorMarkers)
        {
            if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string ToCamelSegment(string segment) =>
        string.IsNullOrEmpty(segment) ? segment : char.ToLowerInvariant(segment[0]) + segment[1..];
}

/// <summary>Maps domain/application exceptions to RFC 7807 Problem Details with a machine-readable `code`.</summary>
public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public const int ClientClosedRequestStatusCode = 499;

    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        if (exception is OperationCanceledException && http.RequestAborted.IsCancellationRequested)
        {
            logger.LogDebug(
                "Request aborted by client on {Method} {Path}",
                http.Request.Method,
                RequestPathRedactor.Redact(http.Request.Path.Value));
            if (!http.Response.HasStarted)
            {
                ApiSecurityHeaders.Apply(http.Response, http.Request.Path);
                http.Response.StatusCode = ClientClosedRequestStatusCode;
            }
            return true;
        }

        var (status, title, code, detail, errors) = exception switch
        {
            AppValidationException v => (StatusCodes.Status400BadRequest, "Validation failed", v.Code, v.Message, v.Errors),
            BadRequestException b => (StatusCodes.Status400BadRequest, "Bad request", b.Code, b.Message, null),
            BadHttpRequestException bh when bh.StatusCode == StatusCodes.Status413PayloadTooLarge =>
                (StatusCodes.Status413PayloadTooLarge, "Payload too large", "payload_too_large",
                    "Request body exceeds the maximum allowed size.", null),
            DomainException d => (StatusCodes.Status400BadRequest, "Domain rule violation", "validation_failed", d.Message, null),
            UnauthorizedException u => (StatusCodes.Status401Unauthorized, "Unauthorized", u.Code, u.Message, null),
            ForbiddenException f => (StatusCodes.Status403Forbidden, "Forbidden", f.Code, f.Message, null),
            NotFoundException n => (StatusCodes.Status404NotFound, "Not found", n.Code, n.Message, null),
            ConflictException c => (StatusCodes.Status409Conflict, "Conflict", c.Code, c.Message, null),
            ServiceUnavailableException s => (StatusCodes.Status503ServiceUnavailable, "Service unavailable", s.Code, s.Message, null),
            ProviderUnavailableException p => (StatusCodes.Status503ServiceUnavailable, "External provider unavailable",
                "provider_unavailable", $"The {SnakeCaseEnumConverter<Domain.Enums.ProviderKind>.ToSnake(p.Provider.ToString())} data provider is temporarily unavailable.", null),
            _ => (StatusCodes.Status500InternalServerError, "Internal server error", "internal_error",
                "An unexpected error occurred.", null),
        };

        if (status >= 500 && exception is not ProviderUnavailableException)
            logger.LogError(exception, "Unhandled exception on {Method} {Path}", http.Request.Method, RequestPathRedactor.Redact(http.Request.Path.Value));

        if (http.Response.HasStarted)
        {
            logger.LogWarning(
                "Cannot write error response after headers have started on {Method} {Path} (StatusCode={StatusCode})",
                http.Request.Method,
                RequestPathRedactor.Redact(http.Request.Path.Value),
                status);
            return true;
        }

        var problem = new ProblemDetails
        {
            Type = $"https://httpstatuses.io/{status}",
            Title = title,
            Status = status,
            Detail = detail,
        };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = http.TraceIdentifier;
        if (errors is not null) problem.Extensions["errors"] = errors;

        ApiSecurityHeaders.Apply(http.Response, http.Request.Path);
        if (http.Request.Path.StartsWithSegments("/api") &&
            StringValues.IsNullOrEmpty(http.Response.Headers.CacheControl))
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.Pragma = "no-cache";
        }

        http.Response.StatusCode = status;
        http.Response.ContentType = "application/problem+json";
        try
        {
            await http.Response.WriteAsJsonAsync(problem, ct);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            logger.LogDebug(
                "Client disconnected while writing error response on {Method} {Path}",
                http.Request.Method,
                RequestPathRedactor.Redact(http.Request.Path.Value));
        }
        return true;
    }
}

internal static class AuthRequestSecurity
{
    public const string RefreshCookieName = "ea_refresh";
    public const string ClientHeader = "X-EpisodeAlert-Client";

    public static void RequireClientHeader(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(ClientHeader, out var value) || string.IsNullOrWhiteSpace(value))
            throw new ForbiddenException($"The '{ClientHeader}' header is required.");
    }

    public static CookieOptions BuildRefreshCookieOptions(IHostEnvironment env, DateTimeOffset expires) => new()
    {
        HttpOnly = true,
        Secure = !env.IsDevelopment() && !env.IsEnvironment("Testing") && !env.IsEnvironment("E2E"),
        SameSite = SameSiteMode.Strict,
        Path = "/api/auth",
        Expires = expires,
    };

    public static void SetRefreshCookie(HttpResponse response, IHostEnvironment env, string token, DateTimeOffset expires) =>
        response.Cookies.Append(RefreshCookieName, token, BuildRefreshCookieOptions(env, expires));

    public static void DeleteRefreshCookie(HttpResponse response, IHostEnvironment env) =>
        response.Cookies.Delete(RefreshCookieName, BuildRefreshCookieOptions(env, DateTimeOffset.UtcNow.AddDays(-1)));
}
