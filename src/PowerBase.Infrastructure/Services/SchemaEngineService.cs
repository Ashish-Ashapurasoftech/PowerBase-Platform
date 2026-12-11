using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Services;

public class SchemaEngineService : ISchemaEngineService
{
    private readonly ITenantConnectionFactory _connectionFactory;
    private readonly SchemaDdlOptions _ddl;
    private readonly ILogger<SchemaEngineService> _logger;
    private readonly DdlRunner _runner;

    private const string GetFieldTypeSqlDataTypeSql = "SELECT SqlDataType FROM core.FieldType WHERE Id = @id";

    public SchemaEngineService(
        ITenantConnectionFactory connectionFactory, IOptions<SchemaDdlOptions>? ddlOptions = null, ILogger<SchemaEngineService>? logger = null)
    {
        _connectionFactory = connectionFactory;
        _ddl = ddlOptions?.Value ?? new SchemaDdlOptions();
        _logger = logger ?? NullLogger<SchemaEngineService>.Instance;
        _runner = new DdlRunner(connectionFactory, _ddl, _logger);
    }

    public async Task CreateTableAsync(AppTable table, CancellationToken ct = default)
    {
        var physicalName = PhysicalNaming.FullTableName(table.Id);
        // One transaction with XACT_ABORT: a lock time-out (1222) does not end a batch on its own, so without it a retry could find the
        // table created but its indexes missing.
        var sql = $"""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            IF NOT EXISTS (SELECT 1 FROM sys.tables t
                          JOIN sys.schemas s ON s.schema_id = t.schema_id
                          WHERE s.name = 'data' AND t.name = '{PhysicalNaming.TableName(table.Id)}')
            BEGIN
                CREATE TABLE {physicalName} (
                    Id         BIGINT IDENTITY(1,1) NOT NULL,
                    PublicId   UNIQUEIDENTIFIER NOT NULL DEFAULT NEWSEQUENTIALID(),
                    IsDeleted  BIT NOT NULL DEFAULT 0,
                    CreatedOn  DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
                    CreatedBy  BIGINT NOT NULL DEFAULT 0,
                    ModifiedOn DATETIME2(3) NULL,
                    ModifiedBy BIGINT NULL,
                    RowVersion ROWVERSION NOT NULL,
                    CONSTRAINT PK_{PhysicalNaming.TableName(table.Id)} PRIMARY KEY CLUSTERED (Id)
                );
                CREATE UNIQUE NONCLUSTERED INDEX UX_{PhysicalNaming.TableName(table.Id)}_PublicId
                    ON {physicalName}(PublicId)
                    WHERE IsDeleted = 0;
                -- Pipeline searches answered by Azure AI Search re-read the records changed recently (the index may not have them yet).
                CREATE NONCLUSTERED INDEX IX_{PhysicalNaming.TableName(table.Id)}_ModifiedOn
                    ON {physicalName}(ModifiedOn)
                    WHERE IsDeleted = 0 AND ModifiedOn IS NOT NULL;
                -- Seeks for role-based ownership filtering (RestrictToCreatedBy)
                CREATE NONCLUSTERED INDEX IX_{PhysicalNaming.TableName(table.Id)}_CreatedBy
                    ON {physicalName}(CreatedBy)
                    WHERE IsDeleted = 0;
                -- Seeks for recent record detection and created-date ordering
                CREATE NONCLUSTERED INDEX IX_{PhysicalNaming.TableName(table.Id)}_CreatedOn
                    ON {physicalName}(CreatedOn)
                    WHERE IsDeleted = 0;
            END
            COMMIT;
            """;

        await RunDdlAsync(table.Id, "CreateTable", null, async () =>
        {
            await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
            await lease.Connection.ExecuteAsync(new CommandDefinition(sql, commandTimeout: _ddl.MetadataCommandTimeoutSeconds, cancellationToken: ct));
        }, ct);
    }

    public Task AddColumnAsync(AppTable table, AppField field, CancellationToken ct = default)
    {
        // Computed fields (Formula) are evaluated at read time and have no physical column.
        if (PhysicalNaming.IsComputedTypeCode(field.TypeCode))
            return Task.CompletedTask;
        return RunDdlAsync(table.Id, "AddColumn", field.Fid, async () =>
        {
            await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
            await AddColumnCoreAsync(table, field, lease.Connection, null, buildReferenceIndex: true, ct);
        }, ct);
    }

    public async Task CreateFieldWithColumnAsync(
        AppTable table, AppField field, Func<System.Data.IDbTransaction, Task> writeMetadata, CancellationToken ct = default)
    {
        if (PhysicalNaming.IsComputedTypeCode(field.TypeCode))
            throw new InvalidOperationException($"A {field.TypeCode} field has no column; create it without the schema engine.");

        await RunDdlAsync(table.Id, "CreateFieldWithColumn", field.Fid, async () =>
        {
            await using var connection = await _connectionFactory.CreateAsync(ct);
            await connection.OpenAsync(ct);
            // XACT_ABORT: a command timeout (the client walks away) rolls the transaction back on the server too, instead of leaving it
            // open on a pooled session with the metadata row and the table's locks held.
            await connection.ExecuteAsync(new CommandDefinition(
                $"SET XACT_ABORT ON; SET LOCK_TIMEOUT {Math.Max(0, _ddl.LockTimeoutMs)};", cancellationToken: ct));
            try
            {
                await using var transaction = await connection.BeginTransactionAsync(ct);
                await connection.ExecuteAsync(new CommandDefinition(AcquireDdlLockSql("Transaction"),
                    new { lockName = DdlLockName(table.Id) }, transaction, cancellationToken: ct));
                await writeMetadata(transaction);
                await AddColumnCoreAsync(table, field, connection, (SqlTransaction)transaction, buildReferenceIndex: false, ct);
                await transaction.CommitAsync(ct);
            }
            finally
            {
                await ResetSessionAsync(connection);
            }
        }, ct);

        if (field.TypeCode == "Reference")
            await EnsureReferenceIndexAfterCreateAsync(table, field);
    }

    /// <summary>The index is for speed only: the field and its column are committed, so a failure here is logged, not thrown (the next
    /// AddColumnAsync / SetUnique on the field, or the consistency check, finds it missing).</summary>
    private async Task EnsureReferenceIndexAfterCreateAsync(AppTable table, AppField field)
    {
        try
        {
            await RunDdlAsync(table.Id, "ReferenceIndex", field.Fid, async () =>
            {
                await using var lease = await OpenDdlConnectionAsync(table.Id, CancellationToken.None);
                await EnsureReferenceIndexAsync(lease.Connection, PhysicalNaming.FullTableName(table.Id), PhysicalNaming.TableName(table.Id),
                    PhysicalNaming.ColumnName(field.Fid!.Value), CancellationToken.None);
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reference index for table {TableId} fid {Fid} was not built after the field was created", table.Id, field.Fid);
        }
    }

    private static async Task ResetSessionAsync(SqlConnection connection)
    {
        try
        {
            if (connection.State == System.Data.ConnectionState.Open)
                await connection.ExecuteAsync(new CommandDefinition("SET XACT_ABORT OFF; SET LOCK_TIMEOUT -1;", commandTimeout: 5));
        }
        catch (Exception)
        {
            // A broken session is not returned to the pool in a usable state anyway.
        }
    }

    private async Task AddColumnCoreAsync(
        AppTable table, AppField field, SqlConnection connection, SqlTransaction? transaction, bool buildReferenceIndex, CancellationToken ct)
    {

        var sqlDataType = await connection.ExecuteScalarAsync<string>(
            new CommandDefinition(GetFieldTypeSqlDataTypeSql, new { id = field.FieldTypeId }, transaction, cancellationToken: ct))
            ?? throw new InvalidOperationException($"Unknown or inactive field type id: {field.FieldTypeId}");

        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection.ConnectionString);
        var supportsEnclaves = builder.ColumnEncryptionSetting == Microsoft.Data.SqlClient.SqlConnectionColumnEncryptionSetting.Enabled;

        // Check if the parent App has encryption enabled — if so, ALL columns store ciphertext
        const string appEncryptedSql = "SELECT IsEncrypted FROM meta.App WHERE Id = @appId AND IsDeleted = 0";
        var appIsEncrypted = await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(appEncryptedSql, new { appId = table.AppId }, transaction, cancellationToken: ct));

        var shouldEncryptColumn = !PhysicalNaming.IsEncryptionExemptTypeCode(field.TypeCode)
            && (appIsEncrypted || field.IsEncrypted);

        var collationClause = "";
        var encryptionClause = "";

        if (shouldEncryptColumn)
        {
            if (supportsEnclaves)
            {
                collationClause = (sqlDataType.Contains("VARCHAR", StringComparison.OrdinalIgnoreCase) || sqlDataType.Contains("CHAR", StringComparison.OrdinalIgnoreCase))
                    ? " COLLATE Latin1_General_BIN2"
                    : "";
                encryptionClause = " ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY = [CEK1], ENCRYPTION_TYPE = RANDOMIZED, ALGORITHM = 'AEAD_AES_256_CBC_HMAC_SHA_256', ENCLAVE_COMPUTATIONS)";
            }
            else
            {
                // Local AES encryption: store as VARCHAR(MAX) to hold the Base64 ciphertext
                sqlDataType = "VARCHAR(MAX)";
            }
        }

        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var tableName = PhysicalNaming.TableName(table.Id);
        var physicalColumn = PhysicalNaming.ColumnName(field.Fid!.Value);

        // Columns always created as NULL — requiredness is enforced by validators, not DDL
        var sql = $"""
            IF NOT EXISTS (
                SELECT 1 FROM sys.columns c
                JOIN sys.tables t ON t.object_id = c.object_id
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE s.name = 'data'
                  AND t.name = '{tableName}'
                  AND c.name = '{physicalColumn}')
            BEGIN
                ALTER TABLE {physicalTable} ADD {physicalColumn} {sqlDataType}{collationClause}{encryptionClause} NULL;
            END
            """;

        await connection.ExecuteAsync(new CommandDefinition(sql, transaction: transaction, commandTimeout: _ddl.MetadataCommandTimeoutSeconds, cancellationToken: ct));

        // A Reference column is what every Summary ("child rows where f_X IN parents"), Lookup parent-delete guard and
        // child listing filters on. Without an index each of those scans the whole child table — minutes at millions of rows.
        // Reference is encryption-exempt (plain BIGINT), so it is always indexable.
        // Inside a create transaction the index is built after COMMIT instead (EnsureReferenceIndexAsync), so the metadata row and the
        // column are never held for the length of an index build.
        if (field.TypeCode == "Reference" && buildReferenceIndex)
            await EnsureReferenceIndexAsync(connection, physicalTable, tableName, physicalColumn, ct);

        // Range fields get a second column for the end/max value
        if (PhysicalNaming.IsRangeTypeCode(field.TypeCode))
        {
            var endColumn = PhysicalNaming.EndColumnName(field.Fid!.Value);
            var endSql = $"""
                IF NOT EXISTS (
                    SELECT 1 FROM sys.columns c
                    JOIN sys.tables t ON t.object_id = c.object_id
                    JOIN sys.schemas s ON s.schema_id = t.schema_id
                    WHERE s.name = 'data'
                      AND t.name = '{tableName}'
                      AND c.name = '{endColumn}')
                BEGIN
                    ALTER TABLE {physicalTable} ADD {endColumn} {sqlDataType}{collationClause}{encryptionClause} NULL;
                END
                """;
            await connection.ExecuteAsync(new CommandDefinition(endSql, transaction: transaction, commandTimeout: _ddl.MetadataCommandTimeoutSeconds, cancellationToken: ct));
        }
    }

    /// <summary>Filtered to live rows so it matches the <c>IsDeleted = 0 AND f_X IN (...)</c> predicate every relationship read uses.
    /// Idempotent. The column is new here, so the build only scans the table once to find it all NULL.</summary>
    private static Task EnsureReferenceIndexAsync(
        System.Data.Common.DbConnection connection, string physicalTable, string tableName, string physicalColumn, CancellationToken ct)
    {
        var indexName = $"IX_{tableName}_{physicalColumn}";
        return connection.ExecuteAsync(new CommandDefinition($"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('{physicalTable}') AND name = '{indexName}')
                CREATE NONCLUSTERED INDEX {indexName}
                    ON {physicalTable}({physicalColumn})
                    WHERE IsDeleted = 0;
            """, commandTimeout: 600, cancellationToken: ct));
    }

    public Task SetUniqueAsync(AppTable table, AppField field, bool enable, CancellationToken ct = default) =>
        RunDdlAsync(table.Id, "SetUnique", field.Fid, () => SetUniqueCoreAsync(table, field, enable, ct), ct, rewritesData: true);

    private async Task SetUniqueCoreAsync(AppTable table, AppField field, bool enable, CancellationToken ct)
    {
        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var physicalColumn = PhysicalNaming.ColumnName(field.Fid!.Value);
        var indexName = $"UX_{PhysicalNaming.TableName(table.Id)}_{physicalColumn}";
        await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
        var connection = lease.Connection;

        // Text, Email, SingleSelect, etc. use NVARCHAR(MAX) in tenant databases. SQL Server
        // cannot use a MAX column as an index key, so index a fixed-size digest instead.
        // NULL/deleted values get a row-specific digest so they do not conflict.
        var maxLength = await connection.ExecuteScalarAsync<short?>(new CommandDefinition($"""
            SELECT c.max_length FROM sys.columns c
            WHERE c.object_id = OBJECT_ID('{physicalTable}') AND c.name = '{physicalColumn}'
            """, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
        if (maxLength is null)
            throw new InvalidOperationException($"Physical column {physicalTable}.{physicalColumn} does not exist.");

        var digestColumn = $"{physicalColumn}_unique_hash";
        var usesDigest = maxLength == -1;
        if (enable)
        {
            if (usesDigest)
            {
                // SQL Server does not allow a filtered index on a computed column.
                // Give deleted and NULL rows a digest based on Id instead.
                await connection.ExecuteAsync(new CommandDefinition($"""
                    IF COL_LENGTH('{physicalTable}', '{digestColumn}') IS NULL
                        ALTER TABLE {physicalTable} ADD {digestColumn} AS
                            (CASE WHEN {physicalColumn} IS NULL OR IsDeleted = 1
                                THEN HASHBYTES('SHA2_256', 0x00 + CONVERT(VARBINARY(8), Id))
                                ELSE HASHBYTES('SHA2_256', 0x01 + CONVERT(VARBINARY(MAX), {physicalColumn}))
                            END) PERSISTED;
                    """, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            }

            var keyColumn = usesDigest ? digestColumn : physicalColumn;
            var filter = usesDigest ? "" : $" WHERE {physicalColumn} IS NOT NULL AND IsDeleted = 0";
            await connection.ExecuteAsync(new CommandDefinition($"""
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('{physicalTable}') AND name = '{indexName}')
                    CREATE UNIQUE NONCLUSTERED INDEX {indexName}
                        ON {physicalTable}({keyColumn}){filter};
                """, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition($"DROP INDEX IF EXISTS {indexName} ON {physicalTable};", commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            if (usesDigest)
                await connection.ExecuteAsync(new CommandDefinition($"ALTER TABLE {physicalTable} DROP COLUMN IF EXISTS {digestColumn};", commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
        }
    }

    public Task WidenIntColumnToDecimalIfNeededAsync(AppTable table, AppField field, CancellationToken ct = default) =>
        RunDdlAsync(table.Id, "WidenIntColumnToDecimalIfNeeded", field.Fid, () => WidenIntColumnToDecimalIfNeededCoreAsync(table, field, ct), ct, rewritesData: true);

    private async Task WidenIntColumnToDecimalIfNeededCoreAsync(AppTable table, AppField field, CancellationToken ct)
    {
        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var tableName = PhysicalNaming.TableName(table.Id);
        var physicalColumn = PhysicalNaming.GetPhysicalColumnName(field);

        // Guarded on the actual physical type (not the catalog row) — only ever widens a
        // genuine legacy INT column to DECIMAL(18,4). A column that's already DECIMAL (or any
        // other type) is left untouched; this is not a general-purpose column-type changer.
        var sql = $"""
            IF EXISTS (
                SELECT 1 FROM sys.columns c
                JOIN sys.types ty ON ty.user_type_id = c.user_type_id
                JOIN sys.tables t ON t.object_id = c.object_id
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE s.name = 'data'
                  AND t.name = '{tableName}'
                  AND c.name = '{physicalColumn}'
                  AND ty.name = 'int')
            BEGIN
                ALTER TABLE {physicalTable} ALTER COLUMN {physicalColumn} DECIMAL(18,4) NULL;
            END
            """;

        await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
        var connection = lease.Connection;
        await connection.ExecuteAsync(new CommandDefinition(sql, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
    }

    public Task SetColumnEncryptionAsync(AppTable table, AppField field, bool isEncrypted, CancellationToken ct = default) =>
        RunDdlAsync(table.Id, "SetColumnEncryption", field.Fid, () => SetColumnEncryptionCoreAsync(table, field, isEncrypted, ct), ct, rewritesData: true);

    private async Task SetColumnEncryptionCoreAsync(AppTable table, AppField field, bool isEncrypted, CancellationToken ct)
    {
        if (PhysicalNaming.IsComputedTypeCode(field.TypeCode) || PhysicalNaming.IsEncryptionExemptTypeCode(field.TypeCode))
            return;

        await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
        var connection = lease.Connection;

        // In an encrypted App every column was created as ciphertext storage regardless of the field flag.
        var appIsEncrypted = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT IsEncrypted FROM meta.App WHERE Id = @appId AND IsDeleted = 0", new { appId = table.AppId }, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
        if (appIsEncrypted)
            return;

        var sqlDataType = await connection.ExecuteScalarAsync<string>(
            new CommandDefinition(GetFieldTypeSqlDataTypeSql, new { id = field.FieldTypeId }, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct))
            ?? throw new InvalidOperationException($"Unknown or inactive field type id: {field.FieldTypeId}");

        // Same column shape AddColumnAsync gives a field created with this encryption setting.
        var collationClause = "";
        var encryptionClause = "";
        if (isEncrypted)
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection.ConnectionString);
            if (builder.ColumnEncryptionSetting == Microsoft.Data.SqlClient.SqlConnectionColumnEncryptionSetting.Enabled)
            {
                collationClause = sqlDataType.Contains("CHAR", StringComparison.OrdinalIgnoreCase) ? " COLLATE Latin1_General_BIN2" : "";
                encryptionClause = " ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY = [CEK1], ENCRYPTION_TYPE = RANDOMIZED, ALGORITHM = 'AEAD_AES_256_CBC_HMAC_SHA_256', ENCLAVE_COMPUTATIONS)";
            }
            else
            {
                sqlDataType = "VARCHAR(MAX)";
            }
        }

        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var tableName = PhysicalNaming.TableName(table.Id);
        var physicalColumn = PhysicalNaming.GetPhysicalColumnName(field);
        var columns = new List<string> { physicalColumn };
        if (PhysicalNaming.IsRangeTypeCode(field.TypeCode))
            columns.Add(PhysicalNaming.EndColumnName(field.Fid!.Value));

        // The unique index (and the digest column a MAX column is indexed through) would block ALTER COLUMN.
        var indexName = $"UX_{tableName}_{physicalColumn}";
        var digestColumn = $"{physicalColumn}_unique_hash";

        // Soft-deleted rows can still hold values. Plaintext converts implicitly into the ciphertext column (and is
        // read back as-is, since decryption falls back to the stored text); ciphertext can't become a DATE/DECIMAL/…,
        // and is unreadable once the field is no longer decrypted, so it is cleared when encryption is turned off.
        var sql = new System.Text.StringBuilder($"""
            DROP INDEX IF EXISTS {indexName} ON {physicalTable};
            ALTER TABLE {physicalTable} DROP COLUMN IF EXISTS {digestColumn};

            """);
        foreach (var column in columns)
        {
            if (!isEncrypted)
                sql.AppendLine($"UPDATE {physicalTable} SET {column} = NULL WHERE {column} IS NOT NULL;");
            sql.AppendLine($"ALTER TABLE {physicalTable} ALTER COLUMN {column} {sqlDataType}{collationClause}{encryptionClause} NULL;");
        }

        await using var tx = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql.ToString(), transaction: tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public Task ConvertColumnToReferenceAsync(
        AppTable table, AppField field, IReadOnlyDictionary<long, long> parentIdByRowId, CancellationToken ct = default,
        PreservedOriginal? preserveUnmatched = null) =>
        RunDdlAsync(table.Id, "ConvertColumnToReference", field.Fid, () => ConvertColumnToReferenceCoreAsync(table, field, parentIdByRowId, ct, preserveUnmatched), ct, rewritesData: true);

    private async Task ConvertColumnToReferenceCoreAsync(
        AppTable table, AppField field, IReadOnlyDictionary<long, long> parentIdByRowId, CancellationToken ct,
        PreservedOriginal? preserveUnmatched = null)
    {
        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var physicalColumn = PhysicalNaming.GetPhysicalColumnName(field);
        var json = System.Text.Json.JsonSerializer.Serialize(parentIdByRowId.Select(p => new { id = p.Key, v = p.Value }));

        await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
        var connection = lease.Connection;
        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            if (preserveUnmatched is not null)
            {
                var originalColumn = PhysicalNaming.GetPhysicalColumnName(preserveUnmatched.Target);
                if (preserveUnmatched.PlainTextByRowId is { Count: > 0 } plain)
                {
                    var plainJson = System.Text.Json.JsonSerializer.Serialize(plain.Select(p => new { id = p.Key, v = p.Value }));
                    await connection.ExecuteAsync(new CommandDefinition($"""
                        UPDATE t SET {originalColumn} = m.v
                        FROM {physicalTable} t
                        JOIN OPENJSON(@plainJson) WITH (id BIGINT '$.id', v NVARCHAR(MAX) '$.v') m ON t.Id = m.id;
                        """, new { plainJson }, tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
                }
                else if (preserveUnmatched.PlainTextByRowId is null)
                {
                    await connection.ExecuteAsync(new CommandDefinition($"""
                        UPDATE {physicalTable} SET {originalColumn} = CONVERT(NVARCHAR(MAX), {physicalColumn})
                        WHERE {physicalColumn} IS NOT NULL
                          AND Id NOT IN (SELECT id FROM OPENJSON(@json) WITH (id BIGINT '$.id'));
                        """, new { json }, tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
                }
            }

            // The first UPDATE swaps each stored value (text, possibly ciphertext) for its parent Record ID;
            // the second clears every row that has none (blank or soft-deleted), so what remains is all numeric.
            await connection.ExecuteAsync(new CommandDefinition($"""
                UPDATE t SET {physicalColumn} = CAST(m.v AS NVARCHAR(50))
                FROM {physicalTable} t
                JOIN OPENJSON(@json) WITH (id BIGINT '$.id', v BIGINT '$.v') m ON t.Id = m.id;

                UPDATE {physicalTable} SET {physicalColumn} = NULL
                WHERE Id NOT IN (SELECT id FROM OPENJSON(@json) WITH (id BIGINT '$.id'));
                """, new { json }, tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                $"ALTER TABLE {physicalTable} ALTER COLUMN {physicalColumn} BIGINT NULL;", transaction: tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            await tx.CommitAsync(ct);
        }
        // A lock wait, timeout or deadlock is not "can't be converted": it goes up to the DDL runner, which rolls back (here) and
        // tries the whole conversion again within the budget, then answers "the table is busy".
        catch (SqlException ex) when (!DdlRetry.IsRetryable(ex.Number))
        {
            await tx.RollbackAsync(ct);
            throw new Domain.Exceptions.ValidationException(new Dictionary<string, string[]>
            {
                ["referenceFieldFid"] = ["This field's column can't be converted (its type, or a unique/indexed setting, doesn't allow it)."],
            });
        }

        // The index every relationship read (and the re-link of unmatched rows) seeks this column with — a column created as a
        // Reference gets it in AddColumnAsync, this one held text or numbers until now. Built after the commit, because it only
        // speeds reads up: failing to build it (e.g. a timeout on a very large table) leaves the conversion in place, and
        // database/scripts/index_reference_columns.sql can build it later. Relationship delete drops it before replacing the column.
        try
        {
            await EnsureReferenceIndexAsync(connection, physicalTable, PhysicalNaming.TableName(table.Id), physicalColumn, ct);
        }
        catch (SqlException ex)
        {
            Console.WriteLine($"[ConvertColumnToReference] {physicalTable}.{physicalColumn} converted, but its reference index was not built: {ex.Message}");
        }
    }

    public Task<bool> RestoreColumnFromReferenceAsync(AppTable table, AppField restoredField, IReadOnlyDictionary<long, string> textByRowId, CancellationToken ct = default) =>
        RunDdlAsync(table.Id, "RestoreColumnFromReference", restoredField.Fid, () => RestoreColumnFromReferenceCoreAsync(table, restoredField, textByRowId, ct), ct, rewritesData: true);

    private async Task<bool> RestoreColumnFromReferenceCoreAsync(AppTable table, AppField restoredField, IReadOnlyDictionary<long, string> textByRowId, CancellationToken ct)
    {
        await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
        var connection = lease.Connection;

        var sqlDataType = await connection.ExecuteScalarAsync<string>(
            new CommandDefinition(GetFieldTypeSqlDataTypeSql, new { id = restoredField.FieldTypeId }, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct))
            ?? throw new InvalidOperationException($"Unknown or inactive field type id: {restoredField.FieldTypeId}");

        // Same rule AddColumnAsync uses: in an encrypted app (or for an encrypted field) the column holds ciphertext.
        // The caller has already encrypted textByRowId then (IRecordRepository.EncryptColumnTextsAsync), so it is stored as
        // given — in the local-AES layout (VARCHAR(MAX) base64). The SQL-enclave layout (column-level encryption) can't
        // take a bulk UPDATE like this one, so that case is left alone.
        var appIsEncrypted = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT IsEncrypted FROM meta.App WHERE Id = @appId AND IsDeleted = 0", new { appId = table.AppId }, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
        if (!PhysicalNaming.IsEncryptionExemptTypeCode(restoredField.TypeCode) && (appIsEncrypted || restoredField.IsEncrypted))
        {
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection.ConnectionString);
            if (builder.ColumnEncryptionSetting == Microsoft.Data.SqlClient.SqlConnectionColumnEncryptionSetting.Enabled) return false;
            sqlDataType = "VARCHAR(MAX)";
        }

        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var tableName = PhysicalNaming.TableName(table.Id);
        var physicalColumn = PhysicalNaming.GetPhysicalColumnName(restoredField);
        var oldColumn = $"{physicalColumn}_ref_old";
        var json = System.Text.Json.JsonSerializer.Serialize(textByRowId.Select(p => new { id = p.Key, v = p.Value }));

        await using var tx = await connection.BeginTransactionAsync(ct);
        try
        {
            // A new column is added (not ALTERed) because BIGINT can't be altered into every target type (e.g. DATE).
            // A "Must be unique" reference also has a filtered unique index (and maybe its digest column) on the column, which
            // blocks the rename: drop them too. The caller rebuilds Unique on the restored column (SetUniqueAsync).
            await connection.ExecuteAsync(new CommandDefinition($"""
                DROP INDEX IF EXISTS IX_{tableName}_{physicalColumn} ON {physicalTable};
                DROP INDEX IF EXISTS UX_{tableName}_{physicalColumn} ON {physicalTable};
                ALTER TABLE {physicalTable} DROP COLUMN IF EXISTS {physicalColumn}_unique_hash;
                """, transaction: tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                $"EXEC sp_rename '{physicalTable}.{physicalColumn}', '{oldColumn}', 'COLUMN';", transaction: tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                $"ALTER TABLE {physicalTable} ADD {physicalColumn} {sqlDataType} NULL;", transaction: tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition($"""
                UPDATE t SET {physicalColumn} = TRY_CONVERT({sqlDataType}, m.v)
                FROM {physicalTable} t
                JOIN OPENJSON(@json) WITH (id BIGINT '$.id', v NVARCHAR(MAX) '$.v') m ON t.Id = m.id;
                """, new { json }, tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                $"ALTER TABLE {physicalTable} DROP COLUMN {oldColumn};", transaction: tx, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return true;
        }
        // As in ConvertColumnToReference: a lock wait, timeout or deadlock goes up to the DDL runner to be tried again.
        catch (SqlException ex) when (!DdlRetry.IsRetryable(ex.Number))
        {
            await tx.RollbackAsync(ct);
            Console.WriteLine($"[RestoreColumnFromReference] {physicalTable}.{physicalColumn} not restored: {ex.Message}");
            return false;
        }
    }

    public Task DropColumnIfExistsAsync(AppTable table, AppField field, CancellationToken ct = default) =>
        RunDdlAsync(table.Id, "DropColumnIfExists", field.Fid, () => DropColumnIfExistsCoreAsync(table, field, ct), ct);

    private async Task DropColumnIfExistsCoreAsync(AppTable table, AppField field, CancellationToken ct)
    {
        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var tableName = PhysicalNaming.TableName(table.Id);
        var physicalColumn = PhysicalNaming.GetPhysicalColumnName(field);

        await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
        var connection = lease.Connection;
        // All or nothing (see CreateTableAsync): a lock time-out part-way would otherwise leave the column without its indexes.
        await connection.ExecuteAsync(new CommandDefinition($"""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DROP INDEX IF EXISTS IX_{tableName}_{physicalColumn} ON {physicalTable};
            DROP INDEX IF EXISTS UX_{tableName}_{physicalColumn} ON {physicalTable};
            ALTER TABLE {physicalTable} DROP COLUMN IF EXISTS {physicalColumn}_unique_hash;
            IF COL_LENGTH('{physicalTable}', '{physicalColumn}') IS NOT NULL
                ALTER TABLE {physicalTable} DROP COLUMN {physicalColumn};
            COMMIT;
            """, commandTimeout: _ddl.MetadataCommandTimeoutSeconds, cancellationToken: ct));
    }

    /// <summary>Leaves room under SQL Server's 1,024 columns per table for the fields users still add.</summary>
    internal const int MaterializedColumnHeadroomLimit = 1000;

    public async Task<bool> EnsureMaterializedColumnAsync(long tableId, int fid, string sqlType, CancellationToken ct = default)
    {
        if (!Compute.SqlColumnType.IsAllowed(sqlType))
            throw new ArgumentException($"'{sqlType}' is not a type a stored column may have.", nameof(sqlType));

        var physicalTable = PhysicalNaming.FullTableName(tableId);
        var column = PhysicalNaming.MaterializedColumnName(fid);
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);

        var existing = await Compute.SqlColumnType.ReadAsync(connection, physicalTable, column, ct: ct);
        if (existing == sqlType) return true;

        if (existing is null)
        {
            var columns = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(@physicalTable)", new { physicalTable }, cancellationToken: ct));
            if (columns >= MaterializedColumnHeadroomLimit) return false;
        }

        // Another type: the stored values are worthless for the new type, so the column is replaced (empty) and rebuilt by the worker.
        // Several fields of one table are built side by side, so their ALTER TABLEs on that table are taken one at a time (a table-wide
        // application lock inside the transaction) and a deadlock with other work on the table is simply tried again.
        var sql = $"""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @r INT;
            EXEC @r = sp_getapplock @Resource = @lockName, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = {DdlLockTimeoutMs};
            IF @r < 0 THROW 50001, 'Timed out waiting for the stored-column DDL lock of the table.', 1;
            DROP INDEX IF EXISTS IX_{PhysicalNaming.TableName(tableId)}_{column} ON {physicalTable};
            DROP INDEX IF EXISTS UX_{PhysicalNaming.TableName(tableId)}_{column} ON {physicalTable};
            IF COL_LENGTH('{physicalTable}', '{column}') IS NOT NULL
                ALTER TABLE {physicalTable} DROP COLUMN {column};
            ALTER TABLE {physicalTable} ADD {column} {sqlType} NULL;
            COMMIT;
            """;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(sql, new { lockName = $"pb_ddl_{PhysicalNaming.TableName(tableId)}" },
                    commandTimeout: DdlCommandTimeoutSeconds, cancellationToken: ct));
                return true;
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1205 && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            }
        }
    }

    /// <summary>An ADD on a big wide table can rewrite the table (minutes): the DDL lock and command wait that long instead of failing.</summary>
    internal const int DdlLockTimeoutMs = 1_200_000;
    internal const int DdlCommandTimeoutSeconds = 1_800;

    public async Task<int> EnsureMaterializedColumnsAsync(long tableId, IReadOnlyList<(int Fid, string SqlType)> columns, CancellationToken ct = default)
    {
        var wanted = columns.Where(c => Compute.SqlColumnType.IsAllowed(c.SqlType)).DistinctBy(c => c.Fid).ToList();
        if (wanted.Count == 0) return 0;

        var physicalTable = PhysicalNaming.FullTableName(tableId);
        var json = System.Text.Json.JsonSerializer.Serialize(
            wanted.Select(c => new { name = PhysicalNaming.MaterializedColumnName(c.Fid), type = c.SqlType }));
        // Inside the table's DDL lock: only the columns still missing are added, all in one ALTER TABLE, and no more than the headroom
        // under the 1,024-column limit allows (the rest stay for the per-field path, which marks them Not allowed).
        var sql = $"""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @r INT;
            EXEC @r = sp_getapplock @Resource = @lockName, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = {DdlLockTimeoutMs};
            IF @r < 0 THROW 50001, 'Timed out waiting for the stored-column DDL lock of the table.', 1;
            DECLARE @room INT = @limit - (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(@table));
            DECLARE @add NVARCHAR(MAX) = N'', @n INT = 0;
            SELECT TOP (CASE WHEN @room > 0 THEN @room ELSE 0 END) @add = @add + N', ' + QUOTENAME(c.name) + N' ' + c.type + N' NULL', @n = @n + 1
            FROM OPENJSON(@json) WITH (name SYSNAME '$.name', type NVARCHAR(40) '$.type') c
            WHERE COL_LENGTH(@table, c.name) IS NULL;
            IF @n > 0
            BEGIN
                DECLARE @ddl NVARCHAR(MAX) = N'ALTER TABLE {physicalTable} ADD ' + STUFF(@add, 1, 2, N'') + N';';
                EXEC sp_executesql @ddl;
            END
            COMMIT;
            SELECT @n;
            """;
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await connection.ExecuteScalarAsync<int>(new CommandDefinition(sql,
                    new { lockName = $"pb_ddl_{PhysicalNaming.TableName(tableId)}", table = physicalTable, json, limit = MaterializedColumnHeadroomLimit },
                    commandTimeout: DdlCommandTimeoutSeconds, cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number == 1205 && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            }
        }
    }

    public async Task DropMaterializedColumnAsync(long tableId, int fid, CancellationToken ct = default)
    {
        var physicalTable = PhysicalNaming.FullTableName(tableId);
        var column = PhysicalNaming.MaterializedColumnName(fid);
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition($"""
            DROP INDEX IF EXISTS IX_{PhysicalNaming.TableName(tableId)}_{column} ON {physicalTable};
            DROP INDEX IF EXISTS UX_{PhysicalNaming.TableName(tableId)}_{column} ON {physicalTable};
            IF COL_LENGTH('{physicalTable}', '{column}') IS NOT NULL
                ALTER TABLE {physicalTable} DROP COLUMN {column};
            """, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<string>> EnsureMaterializedUniqueIndexAsync(long tableId, int fid, CancellationToken ct = default)
    {
        var physicalTable = PhysicalNaming.FullTableName(tableId);
        var column = PhysicalNaming.MaterializedColumnName(fid);
        var indexName = $"UX_{PhysicalNaming.TableName(tableId)}_{column}";
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);

        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(@physicalTable) AND name = @indexName",
            new { physicalTable, indexName }, cancellationToken: ct)) > 0;
        if (exists) return [];

        var duplicates = (await connection.QueryAsync<string>(new CommandDefinition($"""
            SELECT TOP (5) CAST({column} AS NVARCHAR(400))
            FROM {physicalTable}
            WHERE IsDeleted = 0 AND {column} IS NOT NULL
            GROUP BY {column}
            HAVING COUNT(*) > 1
            """, commandTimeout: 600, cancellationToken: ct))).AsList();
        if (duplicates.Count > 0) return duplicates;

        try
        {
            await connection.ExecuteAsync(new CommandDefinition($"""
                CREATE UNIQUE NONCLUSTERED INDEX {indexName} ON {physicalTable} ({column})
                    WHERE IsDeleted = 0 AND {column} IS NOT NULL;
                """, commandTimeout: 600, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number is 1505 or 2601)
        {
            return ["(a value saved while the index was being created)"];   // a duplicate arrived between the check and the index
        }
        return [];
    }

    public async Task DropMaterializedUniqueIndexAsync(long tableId, int fid, CancellationToken ct = default)
    {
        var physicalTable = PhysicalNaming.FullTableName(tableId);
        var indexName = $"UX_{PhysicalNaming.TableName(tableId)}_{PhysicalNaming.MaterializedColumnName(fid)}";
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition($"DROP INDEX IF EXISTS {indexName} ON {physicalTable};", cancellationToken: ct));
    }

    internal static string MaterializedIndexName(long tableId, int fid) =>
        $"IX_{PhysicalNaming.TableName(tableId)}_{PhysicalNaming.MaterializedColumnName(fid)}";

    /// <summary>The CREATE INDEX for a stored column's sort / filter index (the same filter as the table's other indexes).</summary>
    internal static string CreateMaterializedIndexSql(long tableId, int fid, bool online) =>
        $"CREATE NONCLUSTERED INDEX {MaterializedIndexName(tableId, fid)} ON {PhysicalNaming.FullTableName(tableId)} ({PhysicalNaming.MaterializedColumnName(fid)})" +
        $" WHERE IsDeleted = 0{(online ? " WITH (ONLINE = ON)" : "")};";

    public async Task<bool> EnsureMaterializedIndexAsync(long tableId, int fid, CancellationToken ct = default)
    {
        var physicalTable = PhysicalNaming.FullTableName(tableId);
        var indexName = MaterializedIndexName(tableId, fid);
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);

        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(@physicalTable) AND name = @indexName",
            new { physicalTable, indexName }, cancellationToken: ct)) > 0;
        if (exists) return false;

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(CreateMaterializedIndexSql(tableId, fid, online: true), commandTimeout: 3600, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 1712)
        {
            // "Online index operations can only be performed in Enterprise edition" (local Express / Standard): build it offline.
            await connection.ExecuteAsync(new CommandDefinition(CreateMaterializedIndexSql(tableId, fid, online: false), commandTimeout: 3600, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 1913)
        {
            return false;   // another worker created it between the check and the CREATE
        }
        return true;
    }

    public async Task DropMaterializedIndexAsync(long tableId, int fid, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            $"DROP INDEX IF EXISTS {MaterializedIndexName(tableId, fid)} ON {PhysicalNaming.FullTableName(tableId)};", cancellationToken: ct));
    }

    public async Task<IReadOnlySet<int>> ListMaterializedIndexesAsync(long tableId, CancellationToken ct = default)
    {
        var physicalTable = PhysicalNaming.FullTableName(tableId);
        var prefix = $"IX_{PhysicalNaming.TableName(tableId)}_c_";
        await using var connection = await _connectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        var names = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM sys.indexes WHERE object_id = OBJECT_ID(@physicalTable) AND name LIKE @pattern",
            new { physicalTable, pattern = prefix.Replace("_", "[_]") + "%" }, cancellationToken: ct));
        return names.Select(n => int.TryParse(n[prefix.Length..], out var fid) ? fid : (int?)null)
            .Where(f => f.HasValue).Select(f => f!.Value).ToHashSet();
    }

    public Task ScaleNumericColumnForPercentAsync(AppTable table, AppField field, bool toPercent, CancellationToken ct = default) =>
        RunDdlAsync(table.Id, "ScaleNumericColumnForPercent", field.Fid, () => ScaleNumericColumnForPercentCoreAsync(table, field, toPercent, ct), ct, rewritesData: true);

    private async Task ScaleNumericColumnForPercentCoreAsync(AppTable table, AppField field, bool toPercent, CancellationToken ct)
    {
        var physicalTable = PhysicalNaming.FullTableName(table.Id);
        var physicalColumn = PhysicalNaming.GetPhysicalColumnName(field);
        var op = toPercent ? "* 100" : "/ 100";

        var sql = $"UPDATE {physicalTable} SET {physicalColumn} = {physicalColumn} {op} WHERE {physicalColumn} IS NOT NULL;";

        await using var lease = await OpenDdlConnectionAsync(table.Id, ct);
        var connection = lease.Connection;
        await connection.ExecuteAsync(new CommandDefinition(sql, commandTimeout: _ddl.DataCommandTimeoutSeconds, cancellationToken: ct));
    }

    // ── DDL runner (see DdlRunner) ───────────────────────────────────────────────────────────────────────────────────
    private static string DdlLockName(long tableId) => DdlRunner.DdlLockName(tableId);
    private Task RunDdlAsync(long tableId, string operation, int? fid, Func<Task> work, CancellationToken ct, bool rewritesData = false) =>
        _runner.RunDdlAsync(tableId, operation, fid, work, ct, rewritesData);
    private Task<T> RunDdlAsync<T>(long tableId, string operation, int? fid, Func<Task<T>> work, CancellationToken ct, bool rewritesData = false) =>
        _runner.RunDdlAsync(tableId, operation, fid, work, ct, rewritesData);
    private Task<DdlRunner.DdlLease> OpenDdlConnectionAsync(long tableId, CancellationToken ct) => _runner.OpenDdlConnectionAsync(tableId, ct);
    private string AcquireDdlLockSql(string owner) => _runner.AcquireDdlLockSql(owner);
}
