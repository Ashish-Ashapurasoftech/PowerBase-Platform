using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Attributes;
using PowerBase.API.Models;
using PowerBase.Application.Compute;

namespace PowerBase.API.Controllers;

/// <summary>
/// Developer-only, read-only status of the stored-column (compute) work: which tenants have compute on and, per app and table, how many
/// calculated fields are Ready / Waiting / Building / Failed. Opened by URL from a hidden page; not linked from any menu. SuperAdmin only (view and change).
/// </summary>
[ApiController]
[Route("dev/compute-status")]
[RequireSuperAdmin]
[ApiExplorerSettings(IgnoreApi = true)]
public class DevComputeStatusController : ControllerBase
{
    private readonly IComputeStatusReader _reader;

    public DevComputeStatusController(IComputeStatusReader reader) => _reader = reader;

    /// <summary>Every tenant with its compute flag and per-app counts.</summary>
    [HttpGet("tenants")]
    public async Task<IActionResult> Tenants(CancellationToken ct) =>
        Ok(new ApiResponse<object>(await _reader.ListTenantsAsync(ct)));

    /// <summary>One app of one tenant: table-wise counts and each calculated field's status.</summary>
    [HttpGet("tenants/{tenantId:long}/apps/{appId:long}")]
    public async Task<IActionResult> App(long tenantId, long appId, CancellationToken ct)
    {
        var detail = await _reader.GetAppAsync(tenantId, appId, ct);
        return detail is null ? NotFound(new { error = new { code = "APP_NOT_FOUND", message = "App not found." } }) : Ok(new ApiResponse<object>(detail));
    }

    /// <summary>Reports of one app that filter or group on a "Not allowed" computed field (runtime field cache work).</summary>
    [HttpGet("tenants/{tenantId:long}/apps/{appId:long}/reports")]
    public async Task<IActionResult> RuntimeFieldReports(long tenantId, long appId, CancellationToken ct) =>
        await _reader.ListRuntimeFieldReportsAsync(tenantId, appId, ct) is { } rows
            ? Ok(new ApiResponse<object>(rows))
            : NotFound(new { error = new { code = "TENANT_NOT_FOUND", message = "Tenant not found." } });

    /// <summary>Switches compute on or off for one tenant (meta.Tenant.ComputeEnabled). It starts or stops the worker for that tenant.</summary>
    [HttpPatch("tenants/{tenantId:long}/compute")]
    public async Task<IActionResult> SetTenantCompute(long tenantId, [FromBody] SetTenantComputeRequest request, CancellationToken ct) =>
        await _reader.SetTenantComputeAsync(tenantId, request.Enabled, ct)
            ? Ok(new ApiResponse<object>(new { tenantId, computeEnabled = request.Enabled }))
            : NotFound(new { error = new { code = "TENANT_NOT_FOUND", message = "Tenant not found." } });

    /// <summary>
    /// Runs the nightly "Not allowed re-check" now for one tenant: fields the rules allow today are switched on; the worker builds them on
    /// its next poll. Same gates as the nightly job (tenant compute on, Compute:StoreAllCalculatedFields, MinRecordsForStoredColumns).
    /// </summary>
    [HttpPost("tenants/{tenantId:long}/recheck-not-allowed")]
    public async Task<IActionResult> RecheckNotAllowed(long tenantId, CancellationToken ct) =>
        await _reader.RecheckNotAllowedAsync(tenantId, ct) is { } result
            ? Ok(new ApiResponse<object>(result))
            : NotFound(new { error = new { code = "TENANT_NOT_FOUND", message = "Tenant not found." } });

    /// <summary>The app the caller has open (its public id) in the caller's own tenant.</summary>
    [HttpGet("apps/{appPublicId:guid}")]
    public async Task<IActionResult> CurrentApp(Guid appPublicId, CancellationToken ct)
    {
        var detail = await _reader.GetCurrentTenantAppAsync(appPublicId, ct);
        return detail is null ? NotFound(new { error = new { code = "APP_NOT_FOUND", message = "App not found." } }) : Ok(new ApiResponse<object>(detail));
    }
}
public record SetTenantComputeRequest(bool Enabled);
