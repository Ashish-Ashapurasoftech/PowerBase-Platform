using Microsoft.AspNetCore.Mvc;
using PowerBase.Application.Common.TimeZones;
using PowerBase.Application.Pipelines.Queries.GetTimeZones;

namespace PowerBase.API.Controllers;

/// <summary>The time zones a person can pick for an app, a schedule or an import.</summary>
[ApiController]
[Route("")]
public class TimeZonesController : ControllerBase
{
    /// <summary>List the time zones (IANA id and a label with the current UTC offset), sorted by offset.</summary>
    [HttpGet("api/v1/timezones")]
    [ProducesResponseType(typeof(List<TimeZoneDto>), StatusCodes.Status200OK)]
    public IActionResult List() => Ok(TimeZoneCatalog.List());
}
