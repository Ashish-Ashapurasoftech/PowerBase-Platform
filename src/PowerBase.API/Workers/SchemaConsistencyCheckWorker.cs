using Dapper;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.API.Workers;

/// <summary>
/// Once a day (when "SchemaEngine:ConsistencyCheck:Enabled" is on) every ready tenant database is checked for field rows without
/// their column and table rows without their table. Report only: each finding is an Error log line starting "Ghost field" / "Ghost
/// table" (alert B5b), nothing is changed. Runs in the API, not in the compute worker, so no manual worker roll is needed.
/// </summary>
public sealed class SchemaConsistencyCheckWorker(
    IServiceProvider serviceProvider, IOptions<SchemaConsistencyOptions> options, ILogger<SchemaConsistencyCheckWorker> logger) : BackgroundService
{
    private const string ReadyTenantsSql = "SELECT Id FROM meta.Tenant WHERE IsDeleted = 0 AND ProvisioningState = 'Ready'";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(Math.Max(0, o.InitialDelayMinutes)), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromHours(Math.Max(1, o.IntervalHours)), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        List<long> tenants;
        try
        {
            using var scope = serviceProvider.CreateScope();
            await using var conn = scope.ServiceProvider.GetRequiredService<IControlConnectionFactory>().Create();
            await conn.OpenAsync(ct);
            tenants = (await conn.QueryAsync<long>(new CommandDefinition(ReadyTenantsSql, cancellationToken: ct))).AsList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Schema consistency check could not list the tenants");
            return;
        }

        var found = 0;
        foreach (var tenantId in tenants)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var scope = serviceProvider.CreateScope();
                scope.ServiceProvider.GetRequiredService<IQueryContext>().SetTenantId(tenantId);
                var findings = await scope.ServiceProvider.GetRequiredService<ISchemaConsistencyChecker>().CheckAsync(ct);
                foreach (var f in findings)
                {
                    found++;
                    if (f.Kind == "LeftoverColumn")
                        logger.LogWarning("Leftover column: tenant {TenantId} table {TableId} ({TableName}) calculated field {FieldId} fid {Fid} ({FieldName}, {TypeCode}) still has an unused f_ column (harmless; Change Type drops it)",
                            tenantId, f.TableId, f.TableName, f.FieldId, f.Fid, f.FieldName, f.TypeCode);
                    else if (f.Kind == "GhostTable")
                        logger.LogError("Ghost table: tenant {TenantId} table {TableId} ({TableName}) has a table row but no data table",
                            tenantId, f.TableId, f.TableName);
                    else
                        logger.LogError("Ghost field: tenant {TenantId} table {TableId} ({TableName}) field {FieldId} fid {Fid} ({FieldName}, {TypeCode}) has no {What}",
                            tenantId, f.TableId, f.TableName, f.FieldId, f.Fid, f.FieldName, f.TypeCode, f.Kind == "MissingEndColumn" ? "end column" : "column");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Schema consistency check skipped tenant {TenantId}", tenantId);
            }
        }
        logger.LogInformation("Schema consistency check done: {Tenants} tenant database(s), {Findings} finding(s)", tenants.Count, found);
    }
}
