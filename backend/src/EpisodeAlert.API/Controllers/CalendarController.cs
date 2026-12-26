using System.Text;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Authorize]
[Route("api/calendar")]
public sealed class CalendarController(CalendarService calendar, CalendarFeedService feed) : ControllerBase
{
    [HttpGet]
    public Task<CalendarResponse> Get(
        [FromQuery] string? country, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? timeZone,
        [FromQuery] ShowType? showType, [FromQuery] Guid? platform, [FromQuery] ReleaseStatus? status,
        [FromQuery] bool followedOnly = true, [FromQuery] bool includeOriginal = true,
        [FromQuery] bool myServices = false, CancellationToken ct = default)
    {
        string? normalizedCountry = null;
        if (country is not null)
        {
            if (!Countries.TryNormalize(country, out var parsedCountry))
                throw new AppValidationException(new Dictionary<string, string[]> { ["country"] = ["Unsupported country."] });
            normalizedCountry = parsedCountry;
        }
        return calendar.GetAsync(new CalendarQuery(normalizedCountry, from, to, timeZone, showType, platform, status, followedOnly, includeOriginal, myServices), ct);
    }

    [HttpGet("upcoming")]
    public Task<IReadOnlyList<CalendarItemDto>> Upcoming([FromQuery] int limit = 10, CancellationToken ct = default) =>
        calendar.GetUpcomingAsync(limit, ct);

    [HttpGet("today")]
    public Task<IReadOnlyList<CalendarItemDto>> Today(CancellationToken ct) => calendar.GetTodayAsync(ct);

    [HttpGet("missed")]
    public Task<IReadOnlyList<CalendarItemDto>> Missed([FromQuery] int days = 14, [FromQuery] int limit = 10, CancellationToken ct = default) =>
        calendar.GetMissedAsync(days, limit, ct);

    [HttpGet("feed")]
    public Task<CalendarFeedStatusDto> GetFeedStatus(CancellationToken ct) => feed.GetStatusAsync(ct);

    [HttpPost("feed/rotate")]
    public Task<CalendarFeedRotatedDto> RotateFeed(CancellationToken ct) => feed.RotateTokenAsync(ct);

    [HttpDelete("feed")]
    public async Task<IActionResult> RevokeFeed(CancellationToken ct)
    {
        await feed.RevokeAsync(ct);
        return NoContent();
    }

    [AllowAnonymous]
    [EnableRateLimiting("calendar_feed")]
    [HttpGet("feed/{token}.ics")]
    public async Task<IActionResult> GetFeedIcs(string token, CancellationToken ct)
    {
        var ics = await feed.RenderFeedByTokenAsync(token, ct);
        if (ics is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "private, max-age=300";
        Response.Headers.ContentDisposition = "inline; filename=\"episodealert.ics\"";
        return Content(ics, "text/calendar; charset=utf-8", Encoding.UTF8);
    }
}
