using System.Text.RegularExpressions;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Compute;

/// <summary>
/// Which calculated fields give a different answer when the app's time zone changes (docs/timezone-per-app-plan.md, Phase 4, decision D9).
/// A stored column keeps the value as it was worked out, so after a zone change the ones listed here must be worked out again — Quickbase
/// leaves them on the old instant until each record is saved, PowerBase rebuilds them. What reads them (lookups, summaries, other formulas)
/// is found by the caller through the dependency graph (<c>IMaterializedFieldState.InvalidateAsync</c>).
///
/// <para>A formula is zone-dependent when it calls a function that reads the part of a timestamp or builds a timestamp from a date and a
/// time (the list below is the set <c>DateFunctions</c> and <c>ToText</c> resolve in the app zone), or reads the date (<c>Today()</c>).
/// The check is by function name and ignores the argument's type on purpose: <c>Hour([Start time])</c> over a Time of Day does not move, but
/// a rebuild of a column that did not need one costs far less than a stale one.</para>
///
/// <para>A summary or lookup is zone-dependent when its criteria compare to a date relative to today (the same set of value modes
/// <c>MaterializeRules</c> treats as daily), because "today" is the app-zone date.</para>
/// </summary>
public static class ZoneDependence
{
    /// <summary>Formula functions whose answer depends on the app's zone. Keep in step with <c>PowerBase.Formula.Builtins.DateFunctions</c>.</summary>
    public static readonly string[] ZoneFormulaFunctions =
    [
        "Today",
        "Year", "Month", "Day", "Quarter", "WeekDay", "DayOfWeek", "DayOfYear", "Hour", "Minute", "Second",
        "NameOfDay", "NameOfMonth",
        "FirstDayOfMonth", "LastDayOfMonth", "FirstDayOfWeek", "LastDayOfWeek", "FirstDayOfYear", "LastDayOfYear",
        "NextDayOfWeek", "PrevDayOfWeek", "WeekdayAdd", "WeekdaySub",
        "ToDate", "ToTimeOfDay", "ToTimestamp", "ToText",
    ];

    private static readonly Regex ZoneCall = new(
        @"\b(" + string.Join("|", ZoneFormulaFunctions) + @")\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Criteria value modes that resolve to a date relative to today.</summary>
    private static readonly Regex RelativeDateMode = new(
        "\"(today|yesterday|tomorrow|pastDays|futureDays|duringCurrent|duringPrevious|duringNext)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The expression is one that reads or builds a timestamp in the app zone (or the app-zone date).</summary>
    public static bool ExpressionIsZoneDependent(string? expression) => !string.IsNullOrWhiteSpace(expression) && ZoneCall.IsMatch(expression);

    /// <summary>The calculated field's answer depends on the app's zone.</summary>
    public static bool IsZoneDependent(AppField field)
    {
        if (field.IsDeleted) return false;
        switch (field.TypeCode)
        {
            case "Summary":
            case "Lookup":
                return !string.IsNullOrEmpty(field.Settings) && RelativeDateMode.IsMatch(field.Settings);
            default:
                return FormulaTypeMap.ExpressionAndType(field.TypeCode, field.Settings) is { } et && ExpressionIsZoneDependent(et.Expression);
        }
    }

    /// <summary>AppField.Id of every zone-dependent calculated field in <paramref name="fields"/> (the fields of one app).</summary>
    public static IReadOnlyList<long> FieldIds(IEnumerable<AppField> fields) =>
        fields.Where(IsZoneDependent).Select(f => f.Id).ToList();
}
