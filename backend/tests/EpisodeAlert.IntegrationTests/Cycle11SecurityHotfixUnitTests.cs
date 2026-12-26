using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Common;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.IntegrationTests;

public sealed class Cycle11SecurityHotfixUnitTests
{
    [Fact]
    public async Task ValidationActionFilter_MergesDuplicateNormalizedKeys_DeterministicallyWithoutThrowing()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var filter = new ValidationActionFilter(services);

        var modelState = new ModelStateDictionary();
        modelState.AddModelError("", "A non-empty request body is required.");
        modelState.AddModelError("request", "The request field is required.");
        modelState.AddModelError("Request", "The request field is required.");
        modelState.AddModelError("$", "Invalid value.");
        modelState.AddModelError("$.deviceType", "Invalid value.");
        modelState.AddModelError("DeviceType", "Unsupported device type.");
        modelState.AddModelError("$.keys.p256dh", "Missing p256dh.");
        modelState.AddModelError("Keys.P256dh", "Invalid p256dh length.");

        var actionCtx = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor(), modelState);
        var executingCtx = new ActionExecutingContext(actionCtx, [], new Dictionary<string, object?>(), controller: new object());

        var act = () => filter.OnActionExecutionAsync(executingCtx, () => throw new InvalidOperationException("next should not run"));
        var ex = (await act.Should().ThrowAsync<AppValidationException>()).Which;

        ex.Errors.Should().ContainKey("request");
        ex.Errors["request"].Should().BeEquivalentTo(
            "A non-empty request body is required.",
            "Invalid value.",
            "The request field is required.");

        ex.Errors.Should().ContainKey("deviceType");
        ex.Errors["deviceType"].Should().BeEquivalentTo("Invalid value.", "Unsupported device type.");

        ex.Errors.Should().ContainKey("keys.p256dh");
        ex.Errors["keys.p256dh"].Should().BeEquivalentTo("Missing p256dh.", "Invalid p256dh length.");
    }

    [Fact]
    public async Task ValidationActionFilter_SanitizesClrDetails_ParserLocations_AndExceptions()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var filter = new ValidationActionFilter(services);

        var modelState = new ModelStateDictionary();
        modelState.AddModelError(
            "$.deviceType",
            "The JSON value could not be converted to EpisodeAlert.Domain.Enums.DeviceType. Path: $.deviceType | LineNumber: 0 | BytePositionInLine: 18.");
        modelState.AddModelError(
            "$",
            "JSON deserialization for type 'EpisodeAlert.Application.Contracts.LoginRequest' was missing required properties including: 'email', 'password'.");
        modelState.TryAddModelException(
            "$.id",
            new InvalidOperationException("Internal System.Guid failure in EpisodeAlert.API"));
        modelState.AddModelError("email", "Email is required.");

        var actionCtx = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor(), modelState);
        var executingCtx = new ActionExecutingContext(actionCtx, [], new Dictionary<string, object?>(), controller: new object());

        var ex = (await FluentActions.Awaiting(() =>
            filter.OnActionExecutionAsync(executingCtx, () => Task.FromResult<ActionExecutedContext>(null!)))
            .Should().ThrowAsync<AppValidationException>()).Which;

        ex.Errors["deviceType"].Should().Equal("Invalid value.");
        ex.Errors["request"].Should().Equal("Request payload is missing required fields.");
        ex.Errors["id"].Should().Equal("Invalid value.");
        ex.Errors["email"].Should().Equal("Email is required.");

        var serialized = JsonSerializer.Serialize(ex.Errors);
        serialized.Should().NotContain("EpisodeAlert.");
        serialized.Should().NotContain("System.");
        serialized.Should().NotContain("Microsoft.");
        serialized.Should().NotContain("LineNumber");
        serialized.Should().NotContain("BytePositionInLine");
        serialized.Should().NotContain("Path: $");
    }

    [Fact]
    public async Task ValidationActionFilter_FluentValidation_NormalizesAndDeduplicatesKeys()
    {
        var services = new ServiceCollection()
            .AddSingleton<IValidator<DummyRequest>, DuplicateKeyDummyValidator>()
            .BuildServiceProvider();
        var filter = new ValidationActionFilter(services);

        var actionCtx = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor(), new ModelStateDictionary());
        var args = new Dictionary<string, object?> { ["request"] = new DummyRequest() };
        var executingCtx = new ActionExecutingContext(actionCtx, [], args, controller: new object());

        var ex = (await FluentActions.Awaiting(() =>
            filter.OnActionExecutionAsync(executingCtx, () => Task.FromResult<ActionExecutedContext>(null!)))
            .Should().ThrowAsync<AppValidationException>()).Which;

        ex.Errors.Should().ContainKey("keys.p256dh");
        ex.Errors["keys.p256dh"].Should().Equal("Must be valid.", "Too short.");
    }

    [Fact]
    public async Task ApiExceptionHandler_AppliesSecurityHeadersIdempotently_AndRespectsSwaggerExemption()
    {
        var handler = new ApiExceptionHandler(new NoopLogger<ApiExceptionHandler>());

        // 1. /api/* exception response gets all 5 security headers without duplication
        var apiHttp = new DefaultHttpContext();
        apiHttp.Request.Method = HttpMethods.Get;
        apiHttp.Request.Path = "/api/users/me";
        apiHttp.Response.Body = new MemoryStream();
        apiHttp.Response.Headers["X-Content-Type-Options"] = "nosniff"; // pre-existing value must not duplicate

        await handler.TryHandleAsync(apiHttp, new InvalidOperationException("Boom"), CancellationToken.None);

        apiHttp.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        apiHttp.Response.Headers["X-Content-Type-Options"].Should().Equal("nosniff");
        apiHttp.Response.Headers["X-Frame-Options"].Should().Equal("DENY");
        apiHttp.Response.Headers["Referrer-Policy"].Should().Equal("strict-origin-when-cross-origin");
        apiHttp.Response.Headers["Permissions-Policy"].Should().Equal("camera=(), microphone=(), geolocation=()");
        apiHttp.Response.Headers["Content-Security-Policy"].Should().Equal("default-src 'none'; frame-ancestors 'none'");

        // 2. /swagger path keeps the 4 headers and skips default-src 'none' CSP
        var swaggerHttp = new DefaultHttpContext();
        swaggerHttp.Request.Method = HttpMethods.Get;
        swaggerHttp.Request.Path = "/swagger/v1/swagger.json";
        swaggerHttp.Response.Body = new MemoryStream();

        await handler.TryHandleAsync(swaggerHttp, new NotFoundException("Doc"), CancellationToken.None);

        swaggerHttp.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        swaggerHttp.Response.Headers["X-Content-Type-Options"].Should().Equal("nosniff");
        swaggerHttp.Response.Headers["X-Frame-Options"].Should().Equal("DENY");
        swaggerHttp.Response.Headers["Referrer-Policy"].Should().Equal("strict-origin-when-cross-origin");
        swaggerHttp.Response.Headers["Permissions-Policy"].Should().Equal("camera=(), microphone=(), geolocation=()");
        swaggerHttp.Response.Headers.ContainsKey("Content-Security-Policy").Should().BeFalse();
    }

    public sealed record DummyRequest;

    private sealed class DuplicateKeyDummyValidator : AbstractValidator<DummyRequest>
    {
        public DuplicateKeyDummyValidator()
        {
            RuleFor(x => x).Custom((_, ctx) =>
            {
                ctx.AddFailure(new ValidationFailure("$.keys.p256dh", "Must be valid."));
                ctx.AddFailure(new ValidationFailure("Keys.P256dh", "Must be valid."));
                ctx.AddFailure(new ValidationFailure("Keys.P256dh", "Too short."));
            });
        }
    }

    private sealed class NoopLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
