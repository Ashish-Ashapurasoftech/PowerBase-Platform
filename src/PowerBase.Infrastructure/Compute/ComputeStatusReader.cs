using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Compute;

/// <summary>
/// Status of the stored-column (compute) work for the developer status page: tenant flags from the control database, field counts from
/// each tenant database (meta tables only, NOLOCK, no data rows read). The only writes are the two SuperAdmin actions: the tenant
/// compute flag and the "Re-check Not allowed now" button (the nightly re-check, run on demand).
/// </summary>
public sealed class ComputeStatusReader : IComputeStatusReader
{
    private readonly IControlConnectionFactory _control;
    private readonly IServiceScopeFactory _scopes;
    private readonly IQueryContext _queryContext;
    private readonly IMetadataCache _cache;
    private readonly IConfiguration _configuration;

    public ComputeStatusReader(IControlConnectionFactory control, IServiceScopeFactory scopes, IQueryContext queryContext, IMetadataCache cache,
        IConfiguration configuration)
    {
        _configuration = configuration;
        _control = control;
        _scopes = scopes;
        _queryContext = queryContext;
        _cache = cache;
    }

    private const string TenantsSql = """
        SELECT Id AS TenantId, Name AS TenantName, ISNULL(ProvisioningState, 'Ready') AS ProvisioningState,
               CAST(ISNULL(ComputeEnabled, 0) AS BIT) AS ComputeEnabled, DatabaseName
        FROM meta.Tenant
        WHERE IsDeleted = 0
        ORDER BY Id
        """;

    // One status per calculated field (Lookup, Summary, Formula*). Mode/State codes: see MaterializeCodes.
    private const string FieldRows = """
        SELECT a.Id AS AppId, a.PublicId AS AppPublicId, a.Name AS AppName,
               t.Id AS TableId, t.Name AS TableName, f.Id AS FieldId, f.Name AS FieldName, ft.Code AS FieldType,
               f.MaterializedOn,
               CASE WHEN f.MaterializeMode = 1 AND f.MaterializeState = 2 THEN 'Ready'
                    WHEN f.MaterializeMode = 1 AND f.MaterializeState = 1 THEN 'Building'
                    WHEN f.MaterializeMode = 1 AND f.MaterializeState = 3 THEN 'Failed'
                    WHEN f.MaterializeMode = 1 THEN 'Waiting'
                    WHEN f.MaterializeMode = 2 THEN 'NotAllowed'
                    WHEN f.MaterializeMode = 3 THEN 'Excluded'
                    ELSE 'NotDecided' END AS Status
        FROM meta.AppField f WITH (NOLOCK)
        JOIN core.FieldType ft WITH (NOLOCK) ON ft.Id = f.FieldTypeId
        JOIN meta.AppTable t WITH (NOLOCK) ON t.Id = f.AppTableId AND t.IsDeleted = 0
        JOIN meta.App a WITH (NOLOCK) ON a.Id = t.AppId AND a.IsDeleted = 0
        WHERE f.IsDeleted = 0 AND (ft.Code IN ('Lookup', 'Summary') OR ft.Code LIKE 'Formula%')
        """;

    private const string AppsSql = "SELECT Id AS AppId, PublicId AS AppPublicId, Name AS AppName FROM meta.App WITH (NOLOCK) WHERE IsDeleted = 0 ORDER BY Name";

    private const string TablesSql = """
        SELECT t.Id AS TableId, t.Name AS TableName,
               ISNULL((SELECT SUM(p.rows) FROM sys.partitions p
                       WHERE p.object_id = OBJECT_ID(N'data.' + ISNULL(t.PhysicalTableName, CONCAT(N't_', t.Id))) AND p.index_id IN (0, 1)), 0) AS RecordCount
        FROM meta.AppTable t WITH (NOLOCK)
        WHERE t.AppId = @appId AND t.IsDeleted = 0
        ORDER BY t.Name
        """;

    public async Task<IReadOnlyList<ComputeTenantStatus>> ListTenantsAsync(CancellationToken ct = default)
    {
        List<ComputeTenantStatus> tenants;
        await using (var conn = _control.Create())
        {
            await conn.OpenAsync(ct);
            tenants = (await conn.QueryAsync<ComputeTenantStatus>(new CommandDefinition(TenantsSql, cancellationToken: ct))).AsList();
        }

        foreach (var tenant in tenants.Where(t => t.ProvisioningState == "Ready"))
        {
            try
            {
                using var scope = _scopes.CreateScope();
                scope.ServiceProvider.GetRequiredService<IQueryContext>().SetTenantId(tenant.TenantId);
                await using var conn = await scope.ServiceProvider.GetRequiredService<ITenantConnectionFactory>().CreateAsync(ct);
                if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
                var apps = (await conn.QueryAsync<ComputeAppStatus>(new CommandDefinition(AppsSql, cancellationToken: ct))).AsList();
                var rows = (await conn.QueryAsync<FieldRow>(new CommandDefinition(FieldRows, cancellationToken: ct))).AsList();
                var byApp = rows.GroupBy(r => r.AppId).ToDictionary(g => g.Key, g => Count(g));
                foreach (var app in apps)
                    app.Counts = byApp.TryGetValue(app.AppId, out var c) ? c : new ComputeFieldCounts();
                tenant.Apps = apps;
                tenant.Counts = Count(rows);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                tenant.Error = ex.Message;
            }
        }
        return tenants;
    }

    public async Task<ComputeAppDetail?> GetAppAsync(long tenantId, long appId, CancellationToken ct = default)
    {
        ComputeTenantStatus? tenant;
        await using (var conn = _control.Create())
        {
            await conn.OpenAsync(ct);
            tenant = (await conn.QueryAsync<ComputeTenantStatus>(new CommandDefinition(TenantsSql, cancellationToken: ct)))
                .FirstOrDefault(t => t.TenantId == tenantId);
        }
        if (tenant is null) return null;

        using var scope = _scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<IQueryContext>().SetTenantId(tenantId);
        await using var tconn = await scope.ServiceProvider.GetRequiredService<ITenantConnectionFactory>().CreateAsync(ct);
        if (tconn.State != System.Data.ConnectionState.Open) await tconn.OpenAsync(ct);

        var app = (await tconn.QueryAsync<ComputeAppStatus>(new CommandDefinition(AppsSql, cancellationToken: ct)))
            .FirstOrDefault(a => a.AppId == appId);
        if (app is null) return null;

        var rows = (await tconn.QueryAsync<FieldRow>(new CommandDefinition(FieldRows + " AND a.Id = @appId", new { appId }, cancellationToken: ct))).AsList();
        var tables = (await tconn.QueryAsync<ComputeTableStatus>(new CommandDefinition(TablesSql, new { appId }, cancellationToken: ct))).AsList();
        var byTable = rows.GroupBy(r => r.TableId).ToDictionary(g => g.Key, g => Count(g));
        foreach (var table in tables)
            table.Counts = byTable.TryGetValue(table.TableId, out var c) ? c : new ComputeFieldCounts();

        return new ComputeAppDetail
        {
            TenantId = tenant.TenantId,
            TenantName = tenant.TenantName,
            TenantComputeEnabled = tenant.ComputeEnabled,
            AppId = app.AppId,
            AppPublicId = app.AppPublicId,
            AppName = app.AppName,
            Counts = Count(rows),
            Tables = tables,
            Fields = rows
                .OrderBy(r => StatusOrder(r.Status)).ThenBy(r => r.TableName).ThenBy(r => r.FieldName)
                .Select(r => new ComputeFieldStatus
                {
                    FieldId = r.FieldId, TableId = r.TableId, TableName = r.TableName, FieldName = r.FieldName,
                    FieldType = r.FieldType, Status = r.Status, MaterializedOn = r.MaterializedOn
                }).ToList()
        };
    }

    public async Task<ComputeAppDetail?> GetCurrentTenantAppAsync(Guid appPublicId, CancellationToken ct = default)
    {
        var tenantId = _queryContext.TenantId;
        if (tenantId == 0) return null;
        using var scope = _scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<IQueryContext>().SetTenantId(tenantId);
        await using var conn = await scope.ServiceProvider.GetRequiredService<ITenantConnectionFactory>().CreateAsync(ct);
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        var appId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT Id FROM meta.App WITH (NOLOCK) WHERE PublicId = @appPublicId AND IsDeleted = 0", new { appPublicId }, cancellationToken: ct));
        return appId is null ? null : await GetAppAsync(tenantId, appId.Value, ct);
    }

    // Reports that FILTER or GROUP on a "Not allowed" computed field (MaterializeMode = 2): the reports the runtime field cache builds in the
    // background. Same rules as the developer's check query; one app only.
    private const string RuntimeFieldReportsSql = """
        WITH rf AS (
            SELECT f.AppTableId, f.Fid, f.Label, ft.Code AS FieldType, CAST(f.Fid AS varchar(12)) AS s
            FROM meta.AppField f WITH (NOLOCK)
            JOIN core.FieldType ft WITH (NOLOCK) ON ft.Id = f.FieldTypeId
            WHERE f.IsDeleted = 0 AND f.Fid IS NOT NULL AND f.MaterializeMode = 2
              AND (ft.Code IN ('Formula','Lookup','Summary','ReportLink') OR ft.Code LIKE 'Formula%' OR ft.Code LIKE '%Button%')
        )
        SELECT t.Id AS TableId, t.Name AS TableName, r.Id AS ReportId, r.Name AS ReportName, CAST(r.ReportType AS nvarchar(50)) AS ReportType,
               rf.Fid, rf.Label AS FieldLabel, rf.FieldType,
               CASE WHEN u.InFilter = 1 AND u.InGroup = 1 THEN 'Filter+Group' WHEN u.InFilter = 1 THEN 'Filter' ELSE 'Group' END AS UsedIn
        FROM meta.Report r WITH (NOLOCK)
        JOIN meta.AppTable t WITH (NOLOCK) ON t.Id = r.AppTableId AND t.IsDeleted = 0
        JOIN meta.App a WITH (NOLOCK)      ON a.Id = t.AppId      AND a.IsDeleted = 0
        JOIN rf                            ON rf.AppTableId = t.Id
        CROSS APPLY (SELECT
            CASE WHEN ISNULL(JSON_QUERY(r.Definition,'$.FilterTree'),'') LIKE '%"FieldId":' + rf.s + '[,}]%'
                   OR ISNULL(JSON_QUERY(r.Definition,'$.FilterTree'),'') LIKE '%"ValueFieldId":' + rf.s + '[,}]%'
                   OR EXISTS (SELECT 1 FROM OPENJSON(r.Definition,'$.Filters') WITH (FieldId bigint '$.FieldId') x WHERE x.FieldId = rf.Fid)
                   OR EXISTS (SELECT 1 FROM OPENJSON(r.Definition,'$.CustomDynamicFilterFields') x WHERE x.value = rf.s)
                   OR EXISTS (SELECT 1 FROM OPENJSON(r.Definition,'$.CustomDynamicFilterItems') WITH (FieldId bigint '$.FieldId') x WHERE x.FieldId = rf.Fid)
                 THEN 1 ELSE 0 END AS InFilter,
            CASE WHEN EXISTS (SELECT 1 FROM OPENJSON(r.Definition,'$.TableSortGroup') WITH (FieldId bigint '$.FieldId', IsGroup bit '$.IsGroup') x
                              WHERE x.IsGroup = 1 AND x.FieldId = rf.Fid)
                   OR JSON_VALUE(r.Definition,'$.GroupByFieldId') = rf.s
                   OR EXISTS (SELECT 1 FROM OPENJSON(r.Definition,'$.RowGroupLevels') WITH (FieldId bigint '$.FieldId') x WHERE x.FieldId = rf.Fid)
                   OR JSON_VALUE(r.Definition,'$.Chart.SeriesFieldId') = rf.s
                 THEN 1 ELSE 0 END AS InGroup) u
        WHERE r.IsDeleted = 0 AND a.Id = @appId AND ISJSON(r.Definition) = 1 AND (u.InFilter = 1 OR u.InGroup = 1)
        ORDER BY t.Name, r.Name, rf.Fid
        """;

    public async Task<IReadOnlyList<ComputeReportUse>?> ListRuntimeFieldReportsAsync(long tenantId, long appId, CancellationToken ct = default)
    {
        if (tenantId <= 0) return null;
        using var scope = _scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<IQueryContext>().SetTenantId(tenantId);
        await using var conn = await scope.ServiceProvider.GetRequiredService<ITenantConnectionFactory>().CreateAsync(ct);
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        return (await conn.QueryAsync<ComputeReportUse>(new CommandDefinition(RuntimeFieldReportsSql, new { appId }, commandTimeout: 120, cancellationToken: ct))).AsList();
    }

    public async Task<bool> SetTenantComputeAsync(long tenantId, bool enabled, CancellationToken ct = default)
    {
        await using var conn = _control.Create();
        await conn.OpenAsync(ct);
        var rows = await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE meta.Tenant SET ComputeEnabled = @enabled, ModifiedOn = SYSUTCDATETIME() WHERE Id = @tenantId AND IsDeleted = 0",
            new { tenantId, enabled }, cancellationToken: ct));
        _cache.Invalidate(MetadataCacheGroups.GlobalTenant, MetadataCacheGroups.Tenants);
        return rows > 0;
    }

    public async Task<NotAllowedRecheckResult?> RecheckNotAllowedAsync(long tenantId, CancellationToken ct = default)
    {
        if (tenantId <= 0) return null;
        bool? computeEnabled;
        await using (var control = _control.Create())
        {
            await control.OpenAsync(ct);
            computeEnabled = await control.QuerySingleOrDefaultAsync<bool?>(new CommandDefinition(
                "SELECT CAST(ISNULL(ComputeEnabled, 0) AS BIT) FROM meta.Tenant WHERE Id = @tenantId AND IsDeleted = 0",
                new { tenantId }, cancellationToken: ct));
        }
        if (computeEnabled is null) return null;
        // Same gates as the nightly job (ReconciliationWorker): compute tenants only, and only while every calculated field is stored.
        if (computeEnabled != true) return new(tenantId, 0, "Compute is off for this tenant.");
        var options = ComputeConfig.ReadCompute(_configuration);
        if (!options.StoreAllCalculatedFields) return new(tenantId, 0, "Compute:StoreAllCalculatedFields is off.");

        using var scope = _scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IQueryContext>();
        context.SetTenantId(tenantId);
        var connections = scope.ServiceProvider.GetRequiredService<ITenantConnectionFactory>();
        var model = new ComputeModel(await new ComputeSchemaRepository(connections, context).LoadAsync(ct));
        await using var conn = await connections.CreateAsync(ct);
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        var switchedOn = await MaterializeBuilder.SwitchOnAllowedAsync(model, conn, options.MinRecordsForStoredColumns, ct);
        return new(tenantId, switchedOn, null);
    }

    private static int StatusOrder(string status) => status switch
    {
        "Building" => 0, "Failed" => 1, "Waiting" => 2, "NotDecided" => 3, "Ready" => 4, "NotAllowed" => 5, _ => 6
    };

    private static ComputeFieldCounts Count(IEnumerable<FieldRow> rows)
    {
        var c = new ComputeFieldCounts();
        foreach (var r in rows)
        {
            c.Total++;
            switch (r.Status)
            {
                case "Ready": c.Ready++; break;
                case "Waiting": c.Waiting++; break;
                case "Building": c.Building++; break;
                case "Failed": c.Failed++; break;
                case "NotAllowed": c.NotAllowed++; break;
                case "Excluded": c.Excluded++; break;
                default: c.NotDecided++; break;
            }
            if (r.MaterializedOn is { } on && (c.LastBuiltOn is null || on > c.LastBuiltOn)) c.LastBuiltOn = on;
        }
        return c;
    }

    private sealed class FieldRow
    {
        public long AppId { get; set; }
        public Guid AppPublicId { get; set; }
        public string AppName { get; set; } = "";
        public long TableId { get; set; }
        public string TableName { get; set; } = "";
        public long FieldId { get; set; }
        public string FieldName { get; set; } = "";
        public string FieldType { get; set; } = "";
        public DateTime? MaterializedOn { get; set; }
        public string Status { get; set; } = "";
    }
}
