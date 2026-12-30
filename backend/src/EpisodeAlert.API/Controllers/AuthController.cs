using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Users;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Route("api/auth")]
[NoStoreCache]
public sealed class AuthController(IAuthService auth, ICurrentUser currentUser, IHostEnvironment env) : ControllerBase
{
    public const string RefreshCookieName = AuthRequestSecurity.RefreshCookieName;
    public const string ClientHeader = AuthRequestSecurity.ClientHeader;

    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Register(RegisterRequest request, CancellationToken ct)
    {
        var (response, refresh, expires) = await auth.RegisterAsync(request, Client(), ct);
        AuthRequestSecurity.SetRefreshCookie(Response, env, refresh, expires);
        return StatusCode(StatusCodes.Status201Created, response);
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest request, CancellationToken ct)
    {
        var (response, refresh, expires) = await auth.LoginAsync(request, Client(), ct);
        AuthRequestSecurity.SetRefreshCookie(Response, env, refresh, expires);
        return Ok(response);
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Refresh(CancellationToken ct)
    {
        AuthRequestSecurity.RequireClientHeader(Request);
        if (!Request.Cookies.TryGetValue(RefreshCookieName, out var token) || string.IsNullOrWhiteSpace(token))
            throw new UnauthorizedException("Missing refresh token.", "invalid_refresh_token");
        if (token.Length > ApiAuthSecurity.MaxRefreshTokenLength)
            throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
        var (response, refresh, expires) = await auth.RefreshAsync(token, Client(), ct);
        AuthRequestSecurity.SetRefreshCookie(Response, env, refresh, expires);
        return Ok(response);
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        AuthRequestSecurity.RequireClientHeader(Request);
        Request.Cookies.TryGetValue(RefreshCookieName, out var token);
        if (!string.IsNullOrWhiteSpace(token) && token.Length <= ApiAuthSecurity.MaxRefreshTokenLength)
        {
            await auth.LogoutAsync(token, ct);
        }
        AuthRequestSecurity.DeleteRefreshCookie(Response, env);
        return NoContent();
    }

    [HttpGet("sessions")]
    [Authorize]
    public Task<IReadOnlyList<SessionDto>> GetSessions(CancellationToken ct)
    {
        Request.Cookies.TryGetValue(RefreshCookieName, out var token);
        var currentToken = token is { Length: <= ApiAuthSecurity.MaxRefreshTokenLength } ? token : null;
        return auth.GetActiveSessionsAsync(currentUser.UserId, currentToken, ct);
    }

    [HttpDelete("sessions/{familyId:guid}")]
    [Authorize]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> RevokeSession(Guid familyId, CancellationToken ct)
    {
        AuthRequestSecurity.RequireClientHeader(Request);
        Request.Cookies.TryGetValue(RefreshCookieName, out var token);
        var currentToken = token is { Length: <= ApiAuthSecurity.MaxRefreshTokenLength } ? token : null;
        var revokedCurrent = await auth.RevokeSessionAsync(currentUser.UserId, familyId, currentToken, ct);
        if (revokedCurrent)
        {
            AuthRequestSecurity.DeleteRefreshCookie(Response, env);
        }
        return NoContent();
    }

    [HttpPost("logout-all")]
    [Authorize]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> LogoutAll(CancellationToken ct)
    {
        AuthRequestSecurity.RequireClientHeader(Request);
        await auth.LogoutAllAsync(currentUser.UserId, ct);
        AuthRequestSecurity.DeleteRefreshCookie(Response, env);
        return NoContent();
    }

    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken ct)
    {
        await auth.ForgotPasswordAsync(request, ct);
        return Accepted();
    }

    [HttpPost("reset-password")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken ct)
    {
        await auth.ResetPasswordAsync(request, ct);
        return NoContent();
    }

    [HttpPost("verify-email")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> VerifyEmail(VerifyEmailRequest request, CancellationToken ct)
    {
        await auth.ConfirmEmailAsync(request, ct);
        return NoContent();
    }

    [HttpPost("change-password")]
    [Authorize]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken ct)
    {
        AuthRequestSecurity.RequireClientHeader(Request);
        var (refresh, expires) = await auth.ChangePasswordAsync(currentUser.UserId, request, Client(), ct);
        AuthRequestSecurity.SetRefreshCookie(Response, env, refresh, expires);
        return NoContent();
    }

    private ClientInfo Client() => new(HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Headers.UserAgent.ToString());
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class NoStoreCacheAttribute : ResultFilterAttribute
{
    public override void OnResultExecuting(ResultExecutingContext context)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        context.HttpContext.Response.Headers.Pragma = "no-cache";
        base.OnResultExecuting(context);
    }
}
