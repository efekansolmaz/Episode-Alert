using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Authorize]
[Route("api/platforms")]
public sealed class PlatformsController(PlatformService platforms) : ControllerBase
{
    public const int MaxShowIdsCount = 200;
    public const int MaxShowIdsQueryLength = 8192;

    [HttpGet]
    public Task<IReadOnlyList<PlatformDto>> Get([FromQuery] string? country, CancellationToken ct) =>
        platforms.GetAsync(country, ct);

    [HttpGet("discover")]
    [EnableRateLimiting("shows_popular")]
    public Task<DiscoverPlatformsResponse> Discover([FromQuery] string? country, CancellationToken ct) =>
        platforms.GetDiscoverAsync(country, ct);

    [HttpGet("availability")]
    public Task<IReadOnlyList<ShowAvailabilitySummaryDto>> Availability([FromQuery] string? country, [FromQuery] string? showIds, CancellationToken ct)
    {
        List<Guid>? ids = null;
        if (!string.IsNullOrWhiteSpace(showIds))
        {
            if (showIds.Length > MaxShowIdsQueryLength)
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["showIds"] = [$"showIds parameter must not exceed {MaxShowIdsQueryLength} characters."],
                });
            }

            var parts = showIds.Split(',', MaxShowIdsCount + 1, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > MaxShowIdsCount)
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["showIds"] = [$"At most {MaxShowIdsCount} show IDs may be requested at once."],
                });
            }

            ids = parts.Select(s => Guid.TryParse(s, out var g) ? (Guid?)g : null).OfType<Guid>().ToList();
        }
        return platforms.GetAvailabilityAsync(country, ids, ct);
    }
}
