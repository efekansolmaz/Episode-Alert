using Serilog.Context;

namespace EpisodeAlert.API.Common;

/// <summary>
/// Propagates or generates a sanitized X-Correlation-Id header for every HTTP request,
/// aligns HttpContext.TraceIdentifier, echoes X-Correlation-Id on every response, and
/// enriches Serilog LogContext with CorrelationId.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Correlation-Id";
    public const int MaxLength = 64;

    public async Task InvokeAsync(HttpContext context)
    {
        var incoming = context.Request.Headers[HeaderName].FirstOrDefault();
        var correlationId = SanitizeOrGenerate(incoming);

        context.TraceIdentifier = correlationId;
        context.Response.Headers[HeaderName] = correlationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        using (LogContext.PushProperty("CorrelationId", correlationId))
        {
            await next(context);
        }
    }

    public static string SanitizeOrGenerate(string? incoming)
    {
        if (IsValid(incoming))
        {
            return incoming!;
        }
        return Guid.NewGuid().ToString("N");
    }

    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_' and not '.')
            {
                return false;
            }
        }

        return true;
    }
}
