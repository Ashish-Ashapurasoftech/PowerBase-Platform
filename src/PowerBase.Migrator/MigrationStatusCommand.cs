using Microsoft.Data.SqlClient;
using PowerBase.Infrastructure.Migrations;

namespace PowerBase.Migrator;

/// <summary>
/// <c>migrate status</c>: read-only report of which scripts are still pending on the control database and on
/// every provisioned tenant database. It only runs SELECTs; it never creates <c>dbo._migrations</c> and never
/// runs a script.
/// </summary>
public static class MigrationStatusCommand
{
    private sealed record BehindTenant(long Id, int Pending, bool NeverMigrated, long? UsedMb, long? ActivityLogRows);

    /// <returns>0 everything current, 2 something is behind, 1 something could not be read.</returns>
    public static async Task<int> RunAsync(
        string controlConnectionString,
        string controlMigrationsPath,
        string tenantMigrationsPath,
        IReadOnlyList<(long Id, string DatabaseName)> tenants,
        Func<string, string> buildTenantConnectionString)
    {
        var behind = 0;
        var unreadable = 0;

        Console.WriteLine("── Control database ──────────────────────────");
        try
        {
            var control = await MigrationRunner.GetStatusAsync(controlConnectionString, controlMigrationsPath);
            PrintStatus(control, new Dictionary<string, long>(), 0);
            if (!control.IsCurrent) behind++;
        }
        catch (Exception ex)
        {
            PrintUnreadable(ex);
            unreadable++;
        }

        Console.WriteLine();
        Console.WriteLine($"── Tenant databases ({tenants.Count} Ready) ─────────────────");

        // A pending set is printed in full once; later tenants with the identical set say "same as tenant N".
        var seenSets = new Dictionary<string, long>();
        var current = 0;
        var behindTenants = new List<BehindTenant>();

        foreach (var (id, dbName) in tenants)
        {
            Console.Write($"Tenant {id} ({dbName}): ");
            try
            {
                var tenantConnectionString = buildTenantConnectionString(dbName);
                var status = await MigrationRunner.GetStatusAsync(tenantConnectionString, tenantMigrationsPath);
                PrintStatus(status, seenSets, id);

                var (usedMb, activityRows) = await TryReadSizeAsync(tenantConnectionString);
                Console.WriteLine($"    size: {FormatMb(usedMb)} used, audit.ActivityLog {FormatRows(activityRows)}");

                if (status.IsCurrent) current++;
                else behindTenants.Add(new BehindTenant(id, status.Pending.Count, !status.TrackingTableExists, usedMb, activityRows));
            }
            catch (SqlException ex) when (ex.Number == 4060)
            {
                // Same case MigrationRunner's "migrate tenants" skips: the database no longer exists on the server.
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("database does not exist on this server (error 4060), skipped");
                Console.ResetColor();
            }
            catch (Exception ex)
            {
                PrintUnreadable(ex);
                unreadable++;
            }
        }

        behind += behindTenants.Count;

        Console.WriteLine();
        Console.WriteLine($"Tenants current: {current}   behind: {behindTenants.Count}   unreadable: {unreadable}");
        if (behindTenants.Count > 0)
        {
            // Smallest first: a failure or a long index build then hits the least data. Unknown sizes go last.
            Console.WriteLine("Suggested order for the behind tenants (smallest first):");
            foreach (var t in behindTenants.OrderBy(t => t.UsedMb ?? long.MaxValue).ThenBy(t => t.Id))
            {
                Console.WriteLine(
                    $"  tenant {t.Id,-4} {t.Pending,3} pending   {FormatMb(t.UsedMb),10} used   ActivityLog {FormatRows(t.ActivityLogRows)}"
                    + (t.NeverMigrated ? "   (no _migrations table: never migrated)" : ""));
            }
        }

        if (unreadable > 0) return 1;
        return behind > 0 ? 2 : 0;
    }

    /// <summary>
    /// Best effort and read-only: used data size and audit.ActivityLog row count. Scripts 100 and 101 build
    /// non-clustered indexes on audit.ActivityLog (offline: writes to that table wait), so its row count is what
    /// decides how long they take. Returns nulls when the login may not read the metadata.
    /// </summary>
    private static async Task<(long? UsedMb, long? ActivityLogRows)> TryReadSizeAsync(string connectionString)
    {
        const string sql = """
            SELECT
                (SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS BIGINT)) * 8 / 1024
                   FROM sys.database_files WHERE type = 0),
                (SELECT SUM(row_count) FROM sys.dm_db_partition_stats
                  WHERE object_id = OBJECT_ID('audit.ActivityLog') AND index_id IN (0, 1))
            """;
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var cmd = new SqlCommand(sql, connection) { CommandTimeout = 30 };
            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return (null, null);
            return (
                reader.IsDBNull(0) ? null : Convert.ToInt64(reader.GetValue(0)),
                reader.IsDBNull(1) ? null : Convert.ToInt64(reader.GetValue(1)));
        }
        catch (SqlException)
        {
            return (null, null);
        }
    }

    private static string FormatMb(long? mb) => mb is null ? "n/a" : $"{mb:N0} MB";

    private static string FormatRows(long? rows) => rows is null ? "n/a" : $"{rows:N0} rows";

    private static void PrintStatus(MigrationStatus status, Dictionary<string, long> seenSets, long tenantId)
    {
        if (status.IsCurrent)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"current ({status.Total} scripts)");
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"BEHIND, {status.Pending.Count} of {status.Total} pending"
                + (status.TrackingTableExists ? "" : " (no _migrations table)"));
            Console.ResetColor();

            var key = string.Join("|", status.Pending);
            if (seenSets.TryGetValue(key, out var firstTenant))
                Console.WriteLine($"    same pending scripts as tenant {firstTenant}");
            else
            {
                if (tenantId != 0) seenSets[key] = tenantId;
                foreach (var name in status.Pending) Console.WriteLine($"    pending  {name}");
            }
        }

        if (status.AppliedNotInFolder.Count > 0)
        {
            // Usually scripts that were applied from another branch (or renamed since); informational only.
            const int MaxListed = 5;
            var listed = string.Join(", ", status.AppliedNotInFolder.Take(MaxListed));
            var more = status.AppliedNotInFolder.Count > MaxListed ? $" ... and {status.AppliedNotInFolder.Count - MaxListed} more" : "";
            Console.WriteLine($"    note: {status.AppliedNotInFolder.Count} applied script(s) are not in this branch's folder: {listed}{more}");
        }
    }

    private static void PrintUnreadable(Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"could not read status: {ex.Message}");
        Console.ResetColor();
    }
}
