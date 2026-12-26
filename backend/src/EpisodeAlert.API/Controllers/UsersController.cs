using System.Globalization;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Authorize]
[Route("api/users/me")]
public sealed class UsersController(
    UserProfileService profile,
    UserStreamingServicesService streamingServices,
    IAuthService auth,
    ICurrentUser currentUser,
    WatchlistService watchlist,
    ProgressService progress,
    PersonalizedRecommendationsService recommendations,
    UserStatisticsService stats,
    UserExportService export,
    UserImportService import,
    IHostEnvironment env,
    TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public Task<UserProfileDto> GetMe(CancellationToken ct) => profile.GetAsync(ct);

    [HttpPut]
    public async Task<UserProfileDto> UpdateMe(UpdateProfileRequest request, CancellationToken ct)
    {
        await auth.UpdateDisplayNameAsync(currentUser.UserId, request.DisplayName, ct);
        return await profile.GetAsync(ct);
    }

    [HttpDelete]
    [NoStoreCache]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> DeleteMe([FromBody] DeleteAccountRequest request, CancellationToken ct)
    {
        AuthRequestSecurity.RequireClientHeader(Request);
        await auth.DeleteAccountAsync(currentUser.UserId, request.CurrentPassword, ct);
        AuthRequestSecurity.DeleteRefreshCookie(Response, env);
        return NoContent();
    }

    [HttpPut("preferences")]
    public Task<UserProfileDto> UpdatePreferences(PreferencesDto request, CancellationToken ct) =>
        profile.UpdatePreferencesAsync(request, ct);

    [HttpGet("regions")]
    public Task<IReadOnlyList<UserRegionDto>> GetRegions(CancellationToken ct) => profile.GetRegionsAsync(ct);

    [HttpPut("regions")]
    public Task<IReadOnlyList<UserRegionDto>> UpdateRegions(UpdateRegionsRequest request, CancellationToken ct) =>
        profile.UpdateRegionsAsync(request, ct);

    [HttpGet("streaming-services")]
    public Task<UserStreamingServicesResponse> GetStreamingServices(CancellationToken ct) =>
        streamingServices.GetAsync(ct);

    [HttpPut("streaming-services")]
    [EnableRateLimiting("user_streaming_services")]
    public Task<UserStreamingServicesResponse> UpdateStreamingServices(
        [FromBody] UpdateUserStreamingServicesRequest request,
        CancellationToken ct) =>
        streamingServices.ReplaceAsync(request, ct);

    [HttpGet("shows")]
    public Task<PagedResult<UserShowDto>> GetShows(
        [FromQuery] string? q, [FromQuery] ShowType? type, [FromQuery] bool? favorite,
        [FromQuery] string sort = "title", [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] TrackingStatus? status = null, [FromQuery] bool? muted = null,
        [FromQuery] Guid? platformId = null, [FromQuery] string? country = null,
        [FromQuery] bool myServices = false, [FromQuery] bool? unwatchedOnly = null, CancellationToken ct = default) =>
        watchlist.GetAsync(new WatchlistQuery(q, type, favorite, sort, new PageRequest(page, pageSize), status, muted, platformId, country, myServices, unwatchedOnly), ct);

    [HttpGet("recommendations")]
    [NoStoreCache]
    [EnableRateLimiting("users_recommendations")]
    public Task<PersonalizedRecommendationsResponse> GetRecommendations(
        [FromQuery] int limit = PersonalizedRecommendationsService.DefaultLimit,
        CancellationToken ct = default) =>
        recommendations.GetRecommendationsAsync(limit, ct);

    [HttpPut("shows/{id:guid}")]
    public Task<UserShowDto> UpdateUserShow(Guid id, UpdateUserShowRequest request, CancellationToken ct) =>
        watchlist.UpdateAsync(id, request, ct);

    [HttpGet("progress")]
    public Task<IReadOnlyList<ProgressDto>> GetProgress([FromQuery] Guid? showId, CancellationToken ct) =>
        progress.GetAsync(showId, ct);

    [HttpGet("up-next")]
    public Task<IReadOnlyList<UpNextItemDto>> GetUpNext(CancellationToken ct) =>
        progress.GetUpNextAsync(ct);

    [HttpGet("stats")]
    public Task<UserStatsDto> GetStats(CancellationToken ct) => stats.GetStatsAsync(ct);

    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] string format = "json", CancellationToken ct = default)
    {
        var normalized = (format ?? string.Empty).Trim().ToLowerInvariant();
        var stamp = clock.GetUtcNow().UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        if (normalized == "json")
        {
            var payload = await export.ExportJsonAsync(ct);
            Response.Headers.CacheControl = "no-store";
            Response.Headers.ContentDisposition = $"attachment; filename=\"episodealert-export-{stamp}.json\"";
            return Ok(payload);
        }

        if (normalized == "csv")
        {
            Response.Headers.CacheControl = "no-store";
            Response.Headers.ContentDisposition = $"attachment; filename=\"episodealert-export-{stamp}.csv\"";
            Response.ContentType = "text/csv; charset=utf-8";
            await export.WriteCsvAsync(Response.Body, ct);
            return new EmptyResult();
        }

        throw new AppValidationException(new Dictionary<string, string[]>
        {
            ["format"] = ["Format must be 'json' or 'csv'."],
        });
    }

    private const long MaxImportBodyBytes = 2 * 1024 * 1024;

    [HttpPost("import")]
    [RequestSizeLimit(MaxImportBodyBytes)]
    [EnforceMaxContentLength(MaxImportBodyBytes)]
    [EnableRateLimiting("user_import")]
    public Task<UserImportResultDto> Import(
        [FromBody] UserImportRequest request,
        [FromQuery] bool dryRun = false,
        CancellationToken ct = default) =>
        import.ImportAsync(request, dryRun, ct);

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class EnforceMaxContentLengthAttribute(long maxBytes) : Attribute, IAsyncResourceFilter
    {
        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            if (context.HttpContext.Request.ContentLength is { } length && length > maxBytes)
            {
                var problem = new ProblemDetails
                {
                    Type = "https://httpstatuses.io/413",
                    Title = "Payload too large",
                    Status = StatusCodes.Status413PayloadTooLarge,
                    Detail = $"Request body exceeds the maximum allowed size of {maxBytes} bytes.",
                };
                problem.Extensions["code"] = "payload_too_large";
                problem.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
                context.Result = new ObjectResult(problem)
                {
                    StatusCode = StatusCodes.Status413PayloadTooLarge,
                    ContentTypes = { "application/problem+json" },
                };
                return;
            }

            await next();
        }
    }
}
