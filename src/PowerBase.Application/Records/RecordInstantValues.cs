using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.Application.Records;

/// <summary>
/// The one step that turns what a client wrote into a Date &amp; Time field into the UTC instant that is stored (decision D3 of
/// docs/timezone-per-app-plan.md), and the matching step for what is read back.
///
/// <para><b>Write.</b> Text with <c>Z</c> or an offset is that exact instant; text without a zone is a wall-clock time in the app's
/// zone. Azure SQL would otherwise cast such text into DATETIME2 by dropping the offset and keeping the wall clock, so the value is
/// parsed here and bound as a typed UTC <see cref="DateTime"/>. Date, Time of Day and Date Range fields are never touched: they carry no
/// zone.</para>
///
/// <para><b>Read.</b> DATETIME2 comes back with an unspecified kind; <see cref="TagRowInstants"/> marks the Date &amp; Time columns (and
/// Date Created / Date Modified) as UTC so they serialise with a <c>Z</c>. A DATE column stays unspecified and keeps serialising as a
/// plain date.</para>
/// </summary>
public static class RecordInstantValues
{
    /// <summary>True for the field type that holds an instant. Computed (formula) fields are not written, so they never come through here.</summary>
    public static bool IsInstantField(AppField f) =>
        f.TypeCode.Equals("DateTime", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="values"/> with every Date &amp; Time value read as a UTC instant in <paramref name="zone"/>. The same dictionary
    /// comes back when nothing needed to change, so the common case (a record without Date &amp; Time values) allocates nothing.
    /// Values that are blank or not ISO text are left as they were.
    /// </summary>
    public static IReadOnlyDictionary<long, object?> ToInstants(
        IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, object?> values, TimeZoneInfo zone)
    {
        Dictionary<long, object?>? copy = null;
        foreach (var f in fields)
        {
            if (!f.Fid.HasValue || !IsInstantField(f)) continue;
            var key = (long)f.Fid.Value;
            if (!values.TryGetValue(key, out var raw) || raw is null) continue;

            // A JSON element that is a string is read as that string (the controller already unwraps them; a pipeline may not).
            if (raw is System.Text.Json.JsonElement je)
            {
                if (je.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                raw = je.GetString();
            }

            if (!AppTimeZone.TryParseInstant(raw, zone, out var utc)) continue;
            if (raw is DateTime d && d.Kind == DateTimeKind.Utc && d == utc) continue;   // already an instant: nothing to write back

            copy ??= new Dictionary<long, object?>(values);
            copy[key] = utc;
        }
        return copy ?? values;
    }

    /// <summary>The physical columns of a row that hold instants: Date Created, Date Modified and every Date &amp; Time field's column.</summary>
    public static string[] InstantColumns(IEnumerable<AppField> fields)
    {
        var columns = new List<string> { "CreatedOn", "ModifiedOn" };
        foreach (var f in fields)
        {
            if (!f.Fid.HasValue || !IsInstantField(f)) continue;
            var column = PowerBase.Domain.Constants.PhysicalNaming.ColumnName(f.Fid.Value);
            if (!columns.Contains(column)) columns.Add(column);
            if (f.IsSystem && !string.IsNullOrWhiteSpace(f.PhysicalColumnName) && !columns.Contains(f.PhysicalColumnName!))
                columns.Add(f.PhysicalColumnName!);
        }
        return columns.ToArray();
    }

    /// <summary>Marks the given columns of a row read from the database as UTC. Mutates the row, like the decryption that runs next to it.</summary>
    public static void TagColumns(IDictionary<string, object?> row, string[] columns)
    {
        foreach (var column in columns)
            if (row.TryGetValue(column, out var v) && v is DateTime { Kind: not DateTimeKind.Utc } d)
                row[column] = DateTime.SpecifyKind(d, DateTimeKind.Utc);
    }

    /// <summary>One row: <see cref="InstantColumns"/> then <see cref="TagColumns"/>. Callers with many rows work the columns out once instead.</summary>
    public static void TagRowInstants(IDictionary<string, object?> row, IEnumerable<AppField> fields) =>
        TagColumns(row, InstantColumns(fields));
}
