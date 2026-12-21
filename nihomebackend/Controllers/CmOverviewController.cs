using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NihomeBackend.Authorization;
using NihomeBackend.Services;

namespace NihomeBackend.Controllers;

[ApiController, Authorize]
[Route("api/construction/overview")]
[Route("api/v1/construction/overview")]
public sealed class CmOverviewController(ICmOverviewService service) : ControllerBase
{
    [HttpGet("plan"), RequirePermission("construction.tasks", "view")]
    public Task<IActionResult> Plan([FromQuery] CmPageQuery query, CancellationToken ct) =>
        List("plan", query, ct);

    [HttpGet("resources"), RequirePermission("construction.resource-request", "view")]
    public Task<IActionResult> Resources([FromQuery] CmPageQuery query, CancellationToken ct) =>
        List("resources", query, ct);

    [HttpGet("qs"), RequirePermission("construction.qs", "view")]
    public Task<IActionResult> Qs([FromQuery] CmPageQuery query, CancellationToken ct) =>
        List("qs", query, ct);

    [HttpGet("dossiers"), RequirePermission("construction.qa-qc", "view")]
    public Task<IActionResult> Dossiers([FromQuery] CmPageQuery query, CancellationToken ct) =>
        List("dossiers", query, ct);

    [HttpGet("safety"), RequirePermission("construction.hse", "view")]
    public Task<IActionResult> Safety([FromQuery] CmPageQuery query, CancellationToken ct) =>
        List("safety", query, ct);

    [HttpGet("contracts"), RequirePermission("crm.contracts", "view")]
    public Task<IActionResult> Contracts([FromQuery] CmPageQuery query, CancellationToken ct) =>
        List("contracts", query, ct);

    private async Task<IActionResult> List(string section, CmPageQuery query, CancellationToken ct)
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!int.TryParse(raw, out var actor)) return Unauthorized();
        return Ok(await service.ListAsync(section, query, actor, ct));
    }
}
