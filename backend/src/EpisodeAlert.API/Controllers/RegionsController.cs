using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Validation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Route("api/regions")]
public sealed class RegionsController : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    public IReadOnlyList<RegionDto> Get() => Countries.List();
}
