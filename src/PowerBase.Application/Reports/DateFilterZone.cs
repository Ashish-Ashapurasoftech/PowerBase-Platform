using System.Globalization;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.Application.Reports;

/// <summary>
/// Turns "this calendar day" conditions on a Date &amp; Time column into exact UTC instants in the app's time zone
/// (docs/timezone-per-app-plan.md, Phase 5). A Date &amp; Time value is an instant, so "is on 11-15-2026" means the 24 hours (23 or 25 on a
/// daylight-saving change) that day lasts in the app's zone, not the UTC calendar day: <c>[local midnight → UTC, next local midnight → UTC)</c>.
///
/// <para>This runs once, above every consumer of a filter tree, so the SQL builder, the in-memory evaluators (formula fields, encrypted
/// rows) and the search index all see ordinary comparisons of an instant and none of them has to know about zones. A Date column is a
/// zone-less calendar date and is never touched. An app on UTC (the default) is returned unchanged.</para>
/// </summary>
public static class DateFilterZone
{
    private const string DayFormat = "yyyy-MM-dd";
    private const string InstantFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    // "2026-11-15T07:30", "2026-11-15 07:30:00", "2026-11-15T07:30:00.123": a date with a time and no Z or offset.
    private static readonly System.Text.RegularExpressions.Regex ZoneLessDateTime = new(
        @"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The same tree with every whole-day condition on a Date &amp; Time field replaced by the instants that bound that day in
    /// <paramref name="zone"/>. <paramref name="fieldsByFid"/> maps the condition's field id to its field; a condition on a field that is not
    /// in it is left alone.</summary>
    public static FilterGroup? ToInstants(FilterGroup? group, IReadOnlyDictionary<long, AppField>? fieldsByFid, TimeZoneInfo? zone)
    {
        if (group is null || fieldsByFid is null || zone is null || IsUtc(zone)) return group;
        return Rewrite(group, fieldsByFid, zone);
    }

    private static bool IsUtc(TimeZoneInfo zone) =>
        ReferenceEquals(zone, TimeZoneInfo.Utc) || (zone.BaseUtcOffset == TimeSpan.Zero && !zone.SupportsDaylightSavingTime);

    private static FilterGroup Rewrite(FilterGroup group, IReadOnlyDictionary<long, AppField> fields, TimeZoneInfo zone) => new()
    {
        Logic = group.Logic,
        Nodes = group.Nodes.Select(n => n.Condition is { } c
            ? (Window(c, fields, zone) is { } window ? new FilterNode { Group = window } : n)
            : n.Group is { } g ? new FilterNode { Group = Rewrite(g, fields, zone) } : n).ToList(),
    };

    /// <summary>True for a field whose value is an instant: Date &amp; Time, a Date &amp; Time formula, and Date Created / Date Modified.</summary>
    public static bool IsInstantField(AppField field) =>
        IsInstantTypeCode(field.TypeCode) || (field.IsSystem && field.PhysicalColumnName is "CreatedOn" or "ModifiedOn");

    /// <summary>True for the type codes whose value is an instant (Date &amp; Time and its formula).</summary>
    public static bool IsInstantTypeCode(string? typeCode) =>
        typeCode is { } t
        && (t.Equals("DateTime", StringComparison.OrdinalIgnoreCase) || t.Equals("Date_Time", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Timestamp", StringComparison.OrdinalIgnoreCase) || t.Equals("Formula_DateTime", StringComparison.OrdinalIgnoreCase));

    private static FilterGroup? Window(FilterCondition c, IReadOnlyDictionary<long, AppField> fields, TimeZoneInfo zone)
    {
        if (!string.IsNullOrWhiteSpace(c.SubField) || string.IsNullOrEmpty(c.Value)) return null;
        if (!fields.TryGetValue(c.FieldId, out var field) || !IsInstantField(field)) return null;
        var op = c.Operator?.StartsWith("date_", StringComparison.Ordinal) == true ? c.Operator[5..] : c.Operator;
        if (op is not ("eq" or "ne" or "gt" or "gte" or "lt" or "lte")) return null;

        // A date WITH a time and no zone ("2026-11-15T07:30:00", what the filter's date-time picker sends) is the wall clock the user
        // picked, in the app's zone. It becomes the exact instant ("...Z") so the SQL builder and the search index, which read text
        // without a zone as UTC, compare the right moment. Text that already carries Z or an offset is an instant and is left alone.
        if (c.Operator is "eq" or "ne" or "gt" or "gte" or "lt" or "lte" && ZoneLessDateTime.IsMatch(c.Value.Trim())
            && AppTimeZone.TryParseInstant(c.Value, zone, out var instant))
            return new FilterGroup
            {
                Logic = "and",
                Nodes = [new FilterNode
                {
                    Condition = new FilterCondition
                    {
                        FieldId = c.FieldId, Operator = c.Operator, Value = instant.ToString(InstantFormat, CultureInfo.InvariantCulture),
                        ValueMode = "literal", ValueType = c.ValueType,
                    },
                }],
            };

        if (!DateTime.TryParseExact(c.Value, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return null;

        var start = AppTimeZone.StartOfDayUtc(day, zone).ToString(InstantFormat, CultureInfo.InvariantCulture);
        var next = AppTimeZone.StartOfDayUtc(day.AddDays(1), zone).ToString(InstantFormat, CultureInfo.InvariantCulture);

        FilterNode Bound(string bound, string instant) => new()
        {
            Condition = new FilterCondition
            {
                FieldId = c.FieldId, Operator = bound, Value = instant, ValueMode = "literal", ValueType = c.ValueType,
            },
        };

        return op switch
        {
            "eq" => new FilterGroup { Logic = "and", Nodes = [Bound("gte", start), Bound("lt", next)] },
            "ne" => new FilterGroup { Logic = "or", Nodes = [Bound("lt", start), Bound("gte", next)] },
            "gt" => new FilterGroup { Logic = "and", Nodes = [Bound("gte", next)] },
            "gte" => new FilterGroup { Logic = "and", Nodes = [Bound("gte", start)] },
            "lt" => new FilterGroup { Logic = "and", Nodes = [Bound("lt", start)] },
            _ => new FilterGroup { Logic = "and", Nodes = [Bound("lt", next)] },   // lte
        };
    }
}
