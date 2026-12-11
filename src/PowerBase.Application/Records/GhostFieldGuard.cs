using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Records;

/// <summary>
/// Keeps one broken field from breaking a whole read. A field row whose physical column does not exist (a "ghost field": UAT
/// Sessions table, 10 Dec 2026) made every read that selects all of the table's fields fail with <c>Invalid column name 'f_N'</c>,
/// about 4 errors a second until the field was deleted by hand. Here such a read is tried once more without the missing field(s),
/// and an Error is logged ("Ghost field ...", alert B5b) so the field gets fixed. Nothing is written or deleted.
/// </summary>
public static partial class GhostFieldGuard
{
    [GeneratedRegex(@"Invalid column name 'f_(\d+)(?:_e)?'", RegexOptions.CultureInvariant)]
    private static partial Regex MissingColumnPattern();

    /// <summary>The Fids named by "Invalid column name 'f_N'" (or the end column f_N_e) in a database error; empty for any other error.</summary>
    public static IReadOnlySet<int> MissingFids(Exception ex)
    {
        if (ex is not DbException) return new HashSet<int>();
        return MissingColumnPattern().Matches(ex.Message)
            .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToHashSet();
    }

    /// <summary>Runs <paramref name="read"/> with <paramref name="fields"/>; if it fails on missing columns of some of them, runs it once
    /// more without those fields and returns the fields actually used. Any other error, or a missing column that is not one of
    /// <paramref name="fields"/>, is rethrown unchanged.</summary>
    public static async Task<(T Result, IReadOnlyList<AppField> Fields)> ReadAsync<T>(
        IReadOnlyList<AppField> fields, Func<IReadOnlyList<AppField>, Task<T>> read, ILogger logger, long tableId)
    {
        try
        {
            return (await read(fields), fields);
        }
        catch (Exception ex) when (MissingFids(ex) is { Count: > 0 } missing && fields.Any(f => f.Fid is int fid && missing.Contains(fid)))
        {
            var kept = fields.Where(f => !(f.Fid is int fid && missing.Contains(fid))).ToList();
            logger.LogError(ex,
                "Ghost field: table {TableId} field(s) fid {Fids} have a field row but no column; the read went on without them. " +
                "Find and fix them with docs/incidents/ghost-field-2026-12-10/01-ghost-scan.sql",
                tableId, string.Join(",", missing.Order()));
            return (await read(kept), kept);
        }
    }
}
