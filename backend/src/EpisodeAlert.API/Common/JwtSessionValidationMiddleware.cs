using System.Security.Claims;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.API.Common;

internal static class ApiAuthSecurity
{
    public const int MaxBearerTokenLength = 4096;
    public const int MaxRefreshTokenLength = 512;

    public static bool RequiresAuthentication(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is null || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return false;
        }

        return endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null;
    }

    public static bool TryExtractSessionClaims(
        ClaimsPrincipal? principal,
        out Guid userId,
        out Guid familyId,
        out string securityStamp)
    {
        userId = Guid.Empty;
        familyId = Guid.Empty;
        securityStamp = string.Empty;

        var rawUserId = principal?.FindFirstValue(ClaimTypes.NameIdentifier)
                        ?? principal?.FindFirstValue("sub");
        var rawFamilyId = principal?.FindFirstValue(AuthService.FamilyIdClaim);
        var tokenStamp = principal?.FindFirstValue(AuthService.SecurityStampClaim);

        if (!Guid.TryParse(rawUserId, out userId)
            || userId == Guid.Empty
            || !Guid.TryParse(rawFamilyId, out familyId)
            || familyId == Guid.Empty
            || string.IsNullOrEmpty(tokenStamp))
        {
            userId = Guid.Empty;
            familyId = Guid.Empty;
            securityStamp = string.Empty;
            return false;
        }

        securityStamp = tokenStamp;
        return true;
    }

    public static string ResolveClientIpKey(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip is null)
        {
            return "anon";
        }

        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    public static string ResolveRateLimitPartitionKey(HttpContext http)
    {
        if (http.User.Identity?.IsAuthenticated == true)
        {
            var rawUserId = http.User.FindFirstValue(ClaimTypes.NameIdentifier)
                            ?? http.User.FindFirstValue("sub");
            if (Guid.TryParse(rawUserId, out var userId) && userId != Guid.Empty)
            {
                return $"user:{userId:D}";
            }
        }

        return $"ip:{ResolveClientIpKey(http)}";
    }
}

public sealed class JwtSessionValidationMiddleware(RequestDelegate next, TimeProvider timeProvider)
{
    public async Task InvokeAsync(HttpContext context, AppDbContext db)
    {
        if (!ApiAuthSecurity.RequiresAuthentication(context) || context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        if (!ApiAuthSecurity.TryExtractSessionClaims(context.User, out var userId, out var familyId, out var tokenStamp))
        {
            await RejectSessionAsync(context);
            return;
        }

        var now = timeProvider.GetUtcNow();
        var valid = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.SecurityStamp == tokenStamp)
            .AnyAsync(
                _ => db.RefreshTokens.Any(rt =>
                    rt.UserId == userId
                    && rt.FamilyId == familyId
                    && rt.RevokedAt == null
                    && rt.ExpiresAt > now),
                context.RequestAborted);
        if (!valid)
        {
            await RejectSessionAsync(context);
            return;
        }

        await next(context);
    }

    private static Task RejectSessionAsync(HttpContext context)
    {
        context.User = new ClaimsPrincipal(new ClaimsIdentity());
        return context.ChallengeAsync(JwtBearerDefaults.AuthenticationScheme);
    }
}
