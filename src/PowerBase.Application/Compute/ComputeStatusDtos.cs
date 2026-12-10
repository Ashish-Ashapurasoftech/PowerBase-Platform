namespace PowerBase.Application.Compute;

/// <summary>
/// Read-only view of the stored-column (compute) work for the developer status page. Nothing here changes what the worker does.
/// Counts follow meta.AppField: Mode 1 + State 2 = Ready, 1+0 = Waiting, 1+1 = Building, 1+3 = Failed, Mode 2 = Not allowed,
/// Mode 0 = Not decided yet, Mode 3 = Excluded by an admin.
/// </summary>
public sealed class ComputeFieldCounts
{
    public int Total { get; set; }
    public int Ready { get; set; }
    public int Waiting { get; set; }
    public int Building { get; set; }
    public int Failed { get; set; }
    public int NotAllowed { get; set; }
    public int NotDecided { get; set; }
    public int Excluded { get; set; }
    public DateTime? LastBuiltOn { get; set; }
}

public sealed class ComputeAppStatus
{
    public long AppId { get; set; }
    public Guid AppPublicId { get; set; }
    public string AppName { get; set; } = "";
    public ComputeFieldCounts Counts { get; set; } = new();
}

public sealed class ComputeTenantStatus
{
    public long TenantId { get; set; }
    public string TenantName { get; set; } = "";
    public string ProvisioningState { get; set; } = "";
    public bool ComputeEnabled { get; set; }
    public string? DatabaseName { get; set; }
    /// <summary>Set when the tenant database could not be read; Apps is then empty.</summary>
    public string? Error { get; set; }
    public ComputeFieldCounts Counts { get; set; } = new();
    public IReadOnlyList<ComputeAppStatus> Apps { get; set; } = [];
}

public sealed class ComputeTableStatus
{
    public long TableId { get; set; }
    public string TableName { get; set; } = "";
    public long RecordCount { get; set; }
    public ComputeFieldCounts Counts { get; set; } = new();
}

public sealed class ComputeFieldStatus
{
    public long FieldId { get; set; }
    public long TableId { get; set; }
    public string TableName { get; set; } = "";
    public string FieldName { get; set; } = "";
    public string FieldType { get; set; } = "";
    /// <summary>Ready, Waiting, Building, Failed, NotAllowed, NotDecided or Excluded.</summary>
    public string Status { get; set; } = "";
    public DateTime? MaterializedOn { get; set; }
}

public sealed class ComputeAppDetail
{
    public long TenantId { get; set; }
    public string TenantName { get; set; } = "";
    public bool TenantComputeEnabled { get; set; }
    public long AppId { get; set; }
    public Guid AppPublicId { get; set; }
    public string AppName { get; set; } = "";
    public ComputeFieldCounts Counts { get; set; } = new();
    public IReadOnlyList<ComputeTableStatus> Tables { get; set; } = [];
    public IReadOnlyList<ComputeFieldStatus> Fields { get; set; } = [];
}

public interface IComputeStatusReader
{
    /// <summary>Every tenant that is not deleted, with its compute flag and per-app counts (tenant databases that are Ready only).</summary>
    Task<IReadOnlyList<ComputeTenantStatus>> ListTenantsAsync(CancellationToken ct = default);

    /// <summary>One app of one tenant: table-wise counts and every calculated field with its status. Null when the app is not found.</summary>
    Task<ComputeAppDetail?> GetAppAsync(long tenantId, long appId, CancellationToken ct = default);

    /// <summary>The app with this public id in the caller's own tenant. Null when not found.</summary>
    Task<ComputeAppDetail?> GetCurrentTenantAppAsync(Guid appPublicId, CancellationToken ct = default);

    /// <summary>Reports of one app that filter or group on a "Not allowed" computed field. Null when the tenant is not found.</summary>
    Task<IReadOnlyList<ComputeReportUse>?> ListRuntimeFieldReportsAsync(long tenantId, long appId, CancellationToken ct = default);

    /// <summary>Switches compute on or off for one tenant (control meta.Tenant.ComputeEnabled), the same flag as the SQL UPDATE. False when the tenant is not found.</summary>
    Task<bool> SetTenantComputeAsync(long tenantId, bool enabled, CancellationToken ct = default);

    /// <summary>
    /// Runs the nightly "Not allowed re-check" now for one tenant: fields the rules allow today are switched on (not built; the worker
    /// builds them on its next poll). Null when the tenant is not found.
    /// </summary>
    Task<NotAllowedRecheckResult?> RecheckNotAllowedAsync(long tenantId, CancellationToken ct = default);
}

/// <summary>Result of the "Re-check Not allowed now" button. Skipped carries the reason nothing was checked (same gates as the nightly job).</summary>
public sealed record NotAllowedRecheckResult(long TenantId, int SwitchedOn, string? Skipped);

/// <summary>
/// A report that filters or groups on a "Not allowed" computed field (MaterializeMode 2): these fields never get a stored column, so the
/// runtime field cache builds them for the report in the background. One row per report + field.
/// </summary>
public sealed class ComputeReportUse
{
    public long TableId { get; set; }
    public string TableName { get; set; } = "";
    public long ReportId { get; set; }
    public string ReportName { get; set; } = "";
    public string? ReportType { get; set; }
    public long Fid { get; set; }
    public string FieldLabel { get; set; } = "";
    public string FieldType { get; set; } = "";
    /// <summary>Filter, Group or Filter+Group.</summary>
    public string UsedIn { get; set; } = "";
}
