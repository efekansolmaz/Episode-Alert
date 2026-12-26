using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Shows;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Authorize]
[Route("api/episodes")]
public sealed class EpisodesController(ProgressService progress) : ControllerBase
{
    [HttpPut("{id:guid}/progress")]
    public Task<ProgressDto> MarkWatched(Guid id, UpdateProgressRequest? request, CancellationToken ct) =>
        progress.MarkWatchedAsync(id, request ?? new UpdateProgressRequest(null), ct);

    [HttpDelete("{id:guid}/progress")]
    public async Task<IActionResult> Unmark(Guid id, CancellationToken ct)
    {
        await progress.UnmarkAsync(id, ct);
        return NoContent();
    }
}
