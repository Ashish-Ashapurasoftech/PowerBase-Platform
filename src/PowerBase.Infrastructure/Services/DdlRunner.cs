using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Configurations;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// The one way a user-facing schema change runs (SchemaEngineService and Change Type's FieldColumnConversionService): the table's DDL
/// lock (pb_ddl_t_{id}, also taken by the compute worker's stored-column changes), a short lock wait per attempt, retries inside the
/// SchemaEngine:Ddl budget, a log line per attempt, and "the table is busy" (409) when the budget is spent. See DdlRetry.
/// </summary>
public sealed class DdlRunner(ITenantConnectionFactory connectionFactory, SchemaDdlOptions ddl, ILogger logger)
{
    private readonly ITenantConnectionFactory _connectionFactory = connectionFactory;
    private readonly SchemaDdlOptions _ddl = ddl;
    private readonly ILogger _logger = logger;

    public SchemaDdlOptions Options => _ddl;

    // ── DDL runner ─────────────────────────────────────────────────────────────────────────────────────────────────
    // Every user-facing schema change goes through RunDdlAsync + OpenDdlConnectionAsync: the table's DDL lock (pb_ddl_t_{id}, the
    // lock the stored-column changes above take, so user and worker DDL on one table run one at a time), a short lock wait per
    // attempt (a waiting ALTER holds up every later reader of the table), retries inside a total budget, and a log line per
    // attempt. See SchemaDdlOptions and DdlRetry.

    public static string DdlLockName(long tableId) => $"pb_ddl_{PhysicalNaming.TableName(tableId)}";

    public Task RunDdlAsync(long tableId, string operation, int? fid, Func<Task> work, CancellationToken ct, bool rewritesData = false) =>
        RunDdlAsync<bool>(tableId, operation, fid, async () => { await work(); return true; }, ct, rewritesData);

    /// <param name="rewritesData">The change rewrites the table's data (see <see cref="SchemaDdlOptions.DataCommandTimeoutSeconds"/>): a
    /// command timeout is then reported as "took too long", not tried again as if the table were busy.</param>
    public async Task<T> RunDdlAsync<T>(long tableId, string operation, int? fid, Func<Task<T>> work, CancellationToken ct, bool rewritesData = false)
    {
        var budget = TimeSpan.FromSeconds(PowerBase.Application.Import.Jobs.ImportRuntime.Fids is not null
            ? _ddl.ImportTotalBudgetSeconds
            : _ddl.TotalBudgetSeconds);
        var clock = Stopwatch.StartNew();
        var attempts = 0;
        try
        {
            var result = await DdlRetry.RunAsync(
                async n => { attempts = n; return await work(); },
                ex => ex is SqlException sql ? sql.Number : null,
                budget,
                () => clock.Elapsed,
                Task.Delay,
                (n, ex) => OnDdlRetryAsync(tableId, operation, fid, n, clock.Elapsed, ex),
                Random.Shared.NextDouble,
                ct,
                retryCommandTimeout: !rewritesData);
            _logger.LogInformation("DDL {Operation} on table {TableId} fid {Fid} succeeded: attempts {Attempts}, {ElapsedMs} ms",
                operation, tableId, fid, attempts, clock.ElapsedMilliseconds);
            return result;
        }
        catch (DdlBudgetExceededException ex)
        {
            _logger.LogError(ex.InnerException, "DDL {Operation} on table {TableId} fid {Fid} gave up: table busy, attempts {Attempts}, {ElapsedMs} ms",
                operation, tableId, fid, ex.Attempts, clock.ElapsedMilliseconds);
            throw new ConflictException(
                "The table is busy: another change or a long-running task is using it, so this change could not be made. Nothing was changed. Try again in a minute.");
        }
        catch (SqlException ex) when (rewritesData && ex.Number == -2)
        {
            _logger.LogError(ex, "DDL {Operation} on table {TableId} fid {Fid} took longer than {TimeoutSeconds} s and was undone: attempts {Attempts}, {ElapsedMs} ms",
                operation, tableId, fid, _ddl.DataCommandTimeoutSeconds, attempts, clock.ElapsedMilliseconds);
            throw new ConflictException(
                "This change took too long on a table this size and was undone. Nothing was changed. Try again when the app is less busy, or contact support.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "DDL {Operation} on table {TableId} fid {Fid} failed: attempts {Attempts}, {ElapsedMs} ms",
                operation, tableId, fid, attempts, clock.ElapsedMilliseconds);
            throw;
        }
    }

    private async Task OnDdlRetryAsync(long tableId, string operation, int? fid, int attempt, TimeSpan elapsed, Exception ex)
    {
        _logger.LogWarning("DDL {Operation} on table {TableId} fid {Fid} attempt {Attempt} waited too long ({SqlError}) after {ElapsedMs} ms; trying again",
            operation, tableId, fid, attempt, (ex as SqlException)?.Number, (long)elapsed.TotalMilliseconds);
        if (_ddl.LogBlockers)
            await LogBlockersAsync(tableId, operation);
    }

    /// <summary>Best effort, never throws: who blocks whom right now, and the oldest open transactions. Needs VIEW DATABASE STATE.</summary>
    private async Task LogBlockersAsync(long tableId, string operation)
    {
        const string blockersSql = """
            SELECT TOP (10) r.session_id AS SessionId, r.blocking_session_id AS BlockingSessionId, r.wait_type AS WaitType,
                   r.wait_time AS WaitMs, r.command AS Command, SUBSTRING(st.text, 1, 200) AS SqlText
            FROM sys.dm_exec_requests r
            OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) st
            WHERE r.blocking_session_id <> 0
               OR r.session_id IN (SELECT blocking_session_id FROM sys.dm_exec_requests WHERE blocking_session_id <> 0);
            SELECT TOP (5) s.session_id AS SessionId, s.program_name AS ProgramName, s.status AS Status,
                   a.transaction_begin_time AS TransactionBegin
            FROM sys.dm_tran_session_transactions x
            JOIN sys.dm_exec_sessions s ON s.session_id = x.session_id
            JOIN sys.dm_tran_active_transactions a ON a.transaction_id = x.transaction_id
            WHERE s.is_user_process = 1
            ORDER BY a.transaction_begin_time;
            """;
        try
        {
            await using var connection = await _connectionFactory.CreateAsync(CancellationToken.None);
            await connection.OpenAsync(CancellationToken.None);
            await using var grid = await connection.QueryMultipleAsync(new CommandDefinition(blockersSql, commandTimeout: 5));
            var blockers = (await grid.ReadAsync()).ToList();
            var oldest = (await grid.ReadAsync()).ToList();
            _logger.LogWarning("DDL {Operation} on table {TableId}: blocking chain {Blockers}; oldest open transactions {Transactions}",
                operation, tableId, System.Text.Json.JsonSerializer.Serialize(blockers), System.Text.Json.JsonSerializer.Serialize(oldest));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("DDL {Operation} on table {TableId}: could not read the blockers ({Error})", operation, tableId, ex.Message);
        }
    }

    /// <summary>A connection that holds the table's DDL lock (owned by the session) with a short lock wait. Disposing it gives both back.</summary>
    public async Task<DdlLease> OpenDdlConnectionAsync(long tableId, CancellationToken ct)
    {
        var connection = await _connectionFactory.CreateAsync(ct);
        try
        {
            await connection.OpenAsync(ct);
            await connection.ExecuteAsync(new CommandDefinition(
                $"SET LOCK_TIMEOUT {Math.Max(0, _ddl.LockTimeoutMs)};" + AcquireDdlLockSql("Session"),
                new { lockName = DdlLockName(tableId) }, cancellationToken: ct));
            return new DdlLease(connection, DdlLockName(tableId));
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public string AcquireDdlLockSql(string owner) => $"""
        DECLARE @ddlLock INT;
        EXEC @ddlLock = sp_getapplock @Resource = @lockName, @LockMode = 'Exclusive', @LockOwner = '{owner}', @LockTimeout = {Math.Max(0, _ddl.LockTimeoutMs)};
        IF @ddlLock < 0 THROW {DdlRetry.TableLockBusyNumber}, N'Timed out waiting for the DDL lock of the table.', 1;
        """;

    public sealed class DdlLease(SqlConnection connection, string lockName) : IAsyncDisposable
    {
        public SqlConnection Connection { get; } = connection;

        public async ValueTask DisposeAsync()
        {
            try
            {
                // The pooled session outlives this use: give the lock, the lock wait and XACT_ABORT (CreateTable / DropColumn set it) back explicitly.
                if (Connection.State == System.Data.ConnectionState.Open)
                    await Connection.ExecuteAsync(new CommandDefinition(
                        "IF APPLOCK_MODE('public', @lockName, 'Session') <> 'NoLock' EXEC sp_releaseapplock @Resource = @lockName, @LockOwner = 'Session'; SET LOCK_TIMEOUT -1; SET XACT_ABORT OFF;",
                        new { lockName }, commandTimeout: 5));
            }
            catch (Exception)
            {
                // A broken session has released everything already.
            }
            await Connection.DisposeAsync();
        }
    }
}
