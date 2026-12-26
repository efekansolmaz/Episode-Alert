using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Authorize]
[Route("api/shows")]
public sealed class ShowsController(
    ShowCatalogService catalog,
    ShowSyncService sync,
    ShowQueries queries,
    ShowRecommendationsService recommendations,
    WatchlistService watchlist,
    ProgressService progress) : ControllerBase
{
    private static readonly string[] SearchTypes = ["all", "tv", "anime"];
    private static readonly string[] Sorts = ["popular", "trending"];

    [HttpGet("search")]
    [EnableRateLimiting("shows_search")]
    public Task<SearchResponse> Search([FromQuery] string? q, [FromQuery] string type = "all", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Trim().Length is < 2 or > 100)
            throw new AppValidationException(new Dictionary<string, string[]> { ["q"] = ["Search query must be between 2 and 100 characters."] });
        if (!SearchTypes.Contains(type))
            throw new AppValidationException(new Dictionary<string, string[]> { ["type"] = ["Type must be 'all', 'tv' or 'anime'."] });
        return catalog.SearchAsync(q, type, ct);
    }

    [HttpGet("popular")]
    [EnableRateLimiting("shows_popular")]
    public Task<PopularResponse> Popular(
        [FromQuery] ShowType type = ShowType.Tv,
        [FromQuery] string sort = "popular",
        [FromQuery] string? genre = null,
        [FromQuery] string? country = null,
        [FromQuery] int page = 1,
        [FromQuery] string? watchRegion = null,
        [FromQuery] string? platforms = null,
        [FromQuery] string? availability = null,
        CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Sorts.Contains(sort))
            errors["sort"] = ["Sort must be 'popular' or 'trending'."];
        if (!DiscoveryInputValidation.TryNormalizeGenre(genre, out var normalizedGenre))
            errors["genre"] = ["Genre must be 1 to 64 characters and contain only letters, digits, spaces, '-' or '&'."];

        string? normalizedCountry = null;
        if (country is not null)
        {
            if (!Countries.TryNormalize(country, out var parsedCountry))
                errors["country"] = ["Unsupported country."];
            else
                normalizedCountry = parsedCountry;
        }

        string? normalizedWatchRegion = null;
        if (watchRegion is not null)
        {
            if (!Countries.TryNormalize(watchRegion, out var parsedWatchRegion))
                errors["watchRegion"] = ["Unsupported watch region."];
            else
                normalizedWatchRegion = parsedWatchRegion;
        }

        if (!DiscoveryInputValidation.TryParseDiscoverPlatforms(platforms, out var parsedPlatforms, out var platformsError))
            errors["platforms"] = [platformsError!];

        if (!DiscoveryInputValidation.TryParseDiscoverAvailability(availability, out var parsedAvailability, out var availabilityError))
            errors["availability"] = [availabilityError!];

        if (normalizedWatchRegion is not null &&
            !errors.ContainsKey("platforms") &&
            !errors.ContainsKey("availability") &&
            parsedPlatforms.Count == 0 &&
            parsedAvailability.Count == 0)
        {
            errors["watchRegion"] = ["watchRegion requires 'platforms' or 'availability' to be specified."];
        }

        if (errors.Count > 0)
            throw new AppValidationException(errors);

        return catalog.GetPopularAsync(type, sort, normalizedGenre, normalizedCountry, page, normalizedWatchRegion, parsedPlatforms, parsedAvailability, ct);
    }

    [HttpGet("genres")]
    public Task<IReadOnlyList<GenreDto>> Genres([FromQuery] ShowType type = ShowType.Tv, CancellationToken ct = default) =>
        catalog.GetGenresAsync(type, ct);

    [HttpPost("import")]
    [EnableRateLimiting("shows_import")]
    public async Task<ImportShowResponse> Import(ImportShowRequest request, CancellationToken ct) =>
        new(await sync.ImportAsync(request.SourceKey, ct));

    [HttpGet("{id:guid}")]
    public Task<ShowDetailDto> Get(Guid id, CancellationToken ct) => queries.GetDetailAsync(id, ct);

    [HttpGet("{id:guid}/seasons")]
    public Task<IReadOnlyList<SeasonDto>> Seasons(Guid id, CancellationToken ct) => queries.GetSeasonsAsync(id, ct);

    [HttpGet("{id:guid}/episodes")]
    public Task<IReadOnlyList<EpisodeDto>> Episodes(Guid id, [FromQuery] int? season, CancellationToken ct) =>
        queries.GetEpisodesAsync(id, season, ct);

    [HttpGet("{id:guid}/releases")]
    public Task<IReadOnlyList<CalendarItemDto>> Releases(Guid id, [FromQuery] string? country, [FromQuery] bool upcomingOnly = true, CancellationToken ct = default)
    {
        if (country is not null && !Countries.IsSupported(country))
            throw new AppValidationException(new Dictionary<string, string[]> { ["country"] = ["Unsupported country."] });
        return queries.GetReleasesAsync(id, country, upcomingOnly, ct);
    }

    [HttpGet("{id:guid}/availability")]
    public Task<AvailabilityResponse> Availability(Guid id, [FromQuery] string? country, CancellationToken ct)
    {
        string? normalizedCountry = null;
        if (country is not null)
        {
            if (!Countries.TryNormalize(country, out var parsed))
                throw new AppValidationException(new Dictionary<string, string[]> { ["country"] = ["Unsupported country."] });
            normalizedCountry = parsed;
        }
        return queries.GetAvailabilityAsync(id, normalizedCountry, ct);
    }

    [HttpGet("{id:guid}/recommendations")]
    [EnableRateLimiting("shows_popular")]
    public Task<ShowRecommendationsResponse> Recommendations(Guid id, CancellationToken ct) =>
        recommendations.GetRecommendationsAsync(id, ct);

    [HttpPost("{id:guid}/follow")]
    public Task<UserShowDto> Follow(Guid id, CancellationToken ct) => watchlist.FollowAsync(id, ct);

    [HttpDelete("{id:guid}/follow")]
    public async Task<IActionResult> Unfollow(Guid id, CancellationToken ct)
    {
        await watchlist.UnfollowAsync(id, ct);
        return NoContent();
    }

    [HttpPut("{id:guid}/seasons/{seasonNumber:int}/progress")]
    public Task<SeasonProgressDto> MarkSeasonWatched(Guid id, int seasonNumber, [FromBody] UpdateProgressRequest? request, CancellationToken ct) =>
        progress.MarkSeasonWatchedAsync(id, seasonNumber, request ?? new UpdateProgressRequest(null), ct);

    [HttpDelete("{id:guid}/seasons/{seasonNumber:int}/progress")]
    public async Task<IActionResult> UnmarkSeasonWatched(Guid id, int seasonNumber, CancellationToken ct)
    {
        await progress.UnmarkSeasonWatchedAsync(id, seasonNumber, ct);
        return NoContent();
    }

    [HttpPut("{id:guid}/progress/up-to")]
    public Task<ShowProgressUpToDto> MarkWatchedUpTo(Guid id, [FromBody] MarkWatchedUpToRequest? request, CancellationToken ct) =>
        progress.MarkWatchedUpToAsync(id, request, ct);
}
