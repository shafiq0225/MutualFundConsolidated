using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MutualFund.ConsolidatedAPI.Modules.Logs;

[ApiController]
[Route("api/logs")]
[Authorize]
public sealed class LogsController : ControllerBase
{
    private readonly LogsQueryService _queryService;

    public LogsController(LogsQueryService queryService)
    {
        _queryService = queryService;
    }

    [HttpGet("access")]
    public async Task<IActionResult> CheckAccess([FromServices] IAuthorizationService authService)
    {
        var result = await authService.AuthorizeAsync(User, "CanViewLogs");
        return Ok(new { canViewLogs = result.Succeeded });
    }

    [HttpGet("members")]
    [Authorize(Policy = "CanViewLogs")]
    public async Task<IActionResult> GetMembers(CancellationToken ct = default)
    {
        var members = await _queryService.GetFamilyMembersAsync(ct);
        return Ok(members);
    }

    [HttpGet("api")]
    [Authorize(Policy = "CanViewLogs")]
    public async Task<IActionResult> GetApiLogs(
        [FromQuery] string? memberUserId = null,
        [FromQuery] string? level = null,
        [FromQuery] string? search = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int limit = 150,
        CancellationToken ct = default)
    {
        var result = await _queryService.GetApiLogsAsync(
            memberUserId, level, search, fromDate, toDate, limit, ct);
        return Ok(result);
    }

    [HttpGet("activity")]
    [Authorize(Policy = "CanViewLogs")]
    public async Task<IActionResult> GetActivityLogs(
        [FromQuery] string? memberUserId = null,
        [FromQuery] string? category = null,
        [FromQuery] string? search = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int limit = 150,
        CancellationToken ct = default)
    {
        var result = await _queryService.GetActivityLogsAsync(
            memberUserId, category, search, fromDate, toDate, limit, ct);
        return Ok(result);
    }

    [HttpGet("system")]
    [Authorize(Policy = "CanViewLogs")]
    public async Task<IActionResult> GetSystemLogs(
        [FromQuery] string? memberUserId = null,
        [FromQuery] string? search = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var result = await _queryService.GetSystemLogsAsync(
            memberUserId, search, fromDate, toDate, limit, ct);
        return Ok(result);
    }
}
