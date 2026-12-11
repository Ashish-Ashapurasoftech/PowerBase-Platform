using Dapper;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Services;

/// <summary>Runs the reviewed ghost scan (docs/incidents/ghost-field-2026-12-10/01-ghost-scan.sql, A1/A1b/A2) on the tenant database of
/// the current scope. Metadata reads only, READ UNCOMMITTED and a short lock wait, so it never blocks the application.</summary>
public sealed class SchemaConsistencyChecker(ITenantConnectionFactory connectionFactory, IOptions<SchemaConsistencyOptions>? options = null)
    : ISchemaConsistencyChecker
{
    private const string ComputedTypesFilter = """
          AND ft.Code NOT IN ('Formula','Lookup','Summary','ReportLink','ActionButton')
          AND ft.Code NOT LIKE 'Formula[_]%'
          AND ft.Code NOT LIKE 'ActionButton[_]%'
        """;

    private const string CheckSql = $"""
        SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
        SET LOCK_TIMEOUT 5000;
        SELECT 'GhostField' AS Kind, t.Id AS TableId, t.Name AS TableName, f.Id AS FieldId, f.Fid, f.Name AS FieldName, ft.Code AS TypeCode
        FROM meta.AppField f
        JOIN meta.AppTable t   ON t.Id = f.AppTableId AND t.IsDeleted = 0
        JOIN core.FieldType ft ON ft.Id = f.FieldTypeId
        WHERE f.IsDeleted = 0 AND f.Fid IS NOT NULL
        {ComputedTypesFilter}
          AND OBJECT_ID(CONCAT('data.t_', t.Id), 'U') IS NOT NULL
          AND COL_LENGTH(CONCAT('data.t_', t.Id),
                         CASE WHEN f.IsSystem = 1 AND NULLIF(LTRIM(f.PhysicalColumnName), '') IS NOT NULL
                              THEN f.PhysicalColumnName ELSE CONCAT('f_', f.Fid) END) IS NULL
        UNION ALL
        SELECT 'MissingEndColumn', t.Id, t.Name, f.Id, f.Fid, f.Name, ft.Code
        FROM meta.AppField f
        JOIN meta.AppTable t   ON t.Id = f.AppTableId AND t.IsDeleted = 0
        JOIN core.FieldType ft ON ft.Id = f.FieldTypeId
        WHERE f.IsDeleted = 0 AND f.Fid IS NOT NULL AND ft.Code IN ('DateRange','NumericRange')
          AND OBJECT_ID(CONCAT('data.t_', t.Id), 'U') IS NOT NULL
          AND COL_LENGTH(CONCAT('data.t_', t.Id), CONCAT('f_', f.Fid, '_e')) IS NULL
        UNION ALL
        SELECT 'LeftoverColumn', t.Id, t.Name, f.Id, f.Fid, f.Name, ft.Code
        FROM meta.AppField f
        JOIN meta.AppTable t   ON t.Id = f.AppTableId AND t.IsDeleted = 0
        JOIN core.FieldType ft ON ft.Id = f.FieldTypeId
        WHERE f.IsDeleted = 0 AND f.Fid IS NOT NULL AND f.IsSystem = 0
          AND (ft.Code IN ('Formula','Lookup','Summary') OR ft.Code LIKE 'Formula[_]%')
          AND OBJECT_ID(CONCAT('data.t_', t.Id), 'U') IS NOT NULL
          AND COL_LENGTH(CONCAT('data.t_', t.Id), CONCAT('f_', f.Fid)) IS NOT NULL
        UNION ALL
        SELECT 'GhostTable', t.Id, t.Name, NULL, NULL, NULL, NULL
        FROM meta.AppTable t
        WHERE t.IsDeleted = 0 AND OBJECT_ID(CONCAT('data.t_', t.Id), 'U') IS NULL;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        SET LOCK_TIMEOUT -1;
        """;

    public async Task<IReadOnlyList<SchemaInconsistency>> CheckAsync(CancellationToken ct = default)
    {
        await using var connection = await connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        var rows = await connection.QueryAsync<SchemaInconsistency>(new CommandDefinition(CheckSql,
            commandTimeout: options?.Value.CommandTimeoutSeconds ?? 120, cancellationToken: ct));
        return rows.AsList();
    }
}
