using System;
using System.Globalization;
using System.Text.RegularExpressions;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Pipelines;

/// <summary>How a filter rule is evaluated.</summary>
public enum PipelineFilterMode
{
    /// <summary>Condition steps, Search Records and everything else: the evaluator's own rules.</summary>
    Default,
    /// <summary>A record trigger's filter, exactly as a Quickbase pipeline evaluates it.</summary>
    QuickbaseTrigger,
    /// <summary>The part of a record trigger's filter Quickbase applies before a pipeline run exists (its table webhook query). A change
    /// that passes it but fails <see cref="QuickbaseTrigger"/> gets a run "Discarded due to filter conditions"; one that fails it gets no
    /// run at all. A bulk trigger applies only this part.</summary>
    QuickbasePrefilter
}

/// <summary>
/// Record-trigger filter rules as Quickbase pipelines evaluate them — measured on Quickbase ("Test" app, "Filter Matrix", 2026-12-09):
/// <list type="bullet">
/// <item>Pipeline-side rules (ends with, regex, between, more / less than, on a date, any Duration rule) are not part of Quickbase's
/// prefilter: every change reaches the pipeline and the failing ones are discarded there. On a bulk trigger they are not applied at all.</item>
/// <item>"matches regex" searches the text, case-sensitive ((?i) turns case off); a blank text never matches; a non-text field never does.</item>
/// <item>"between" includes both ends; on a date &amp; time the end is the end date's midnight (UTC), not the whole end day.</item>
/// <item>"more than / less than n units ago | from now | before | after a date": an instant n units from now (UTC) or from the date's UTC
/// midnight; "less than n days ago" also holds for every later date.</item>
/// <item>"after / before" a date with a time compares the instant (strictly); a plain date keeps the UTC-day comparison.</item>
/// <item>A time of day is text "hh:mm AM" in a pipeline ("is 10:30" never holds, "contains AM" does); the prefilter compares it as a time.</item>
/// <item>A Duration compares in milliseconds (a stored minute is 60000).</item>
/// <item>Text "greater / less than" a number: the prefilter orders text (a blank text is less than anything); the pipeline needs a number.</item>
/// </list>
/// Null when the rule is evaluated the evaluator's usual way.
/// </summary>
public static class PipelineQuickbaseTriggerFilter
{
    public const string RelativeSpanPrefix = "@relative-span|";

    /// <summary>A Search Records condition SQL cannot evaluate (matches regex, more / less than n units ago …): its operator carries this
    /// prefix and it is matched in memory, the way Quickbase's search matches it ("Search Filter Check", Test app, 2026-12-11).</summary>
    public const string SearchMemoryOperatorPrefix = "qb-memory:";

    /// <summary>Whether a Search Records rule is matched in memory (see <see cref="SearchMemoryOperatorPrefix"/>).</summary>
    public static bool IsSearchMemoryOperator(string? op)
    {
        var o = Op(op);
        return IsRegexOperator(o, out _) || IsRelativeSpanOperator(o);
    }
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The clock "now" is read from (tests set it).</summary>
    public static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public static string Op(string? op) => (op ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');

    public static bool IsRegexOperator(string op, out bool negated)
    {
        negated = op is "not-matches-regex" or "not-matches";
        return negated || op is "matches-regex" or "matches";
    }

    public static bool IsRelativeSpanOperator(string op) => op is "relative-more-than" or "relative-less-than";

    /// <summary>A rule Quickbase evaluates inside the pipeline (so a failing change still gets a discarded run).</summary>
    public static bool IsPipelineSide(TriggerFilterRule rule, AppField field)
    {
        var op = Op(rule.Operator);
        if (IsDuration(field)) return true;
        if (op is "ends-with" or "not-ends-with" || IsRegexOperator(op, out _) || IsRelativeSpanOperator(op)) return true;
        if (PipelineFilterEvaluator.IsBetweenOperator(rule.Operator, out _)) return true;
        // "is / is not" a fixed day is Quickbase's "is on a date" (both in the pipeline); "is today" is applied up front, "is not today"
        // in the pipeline (Filter Matrix TZE R1/R2/R3, 2026-12-09).
        if (PipelineFilterEvaluator.GetTypeCategory(field) == "DATE" && IsDayOperator(op, out var notOnDay)
            && (notOnDay || !(rule.Value ?? string.Empty).StartsWith("@relative-", StringComparison.Ordinal)))
            return true;
        return false;
    }

    public static bool? Evaluate(TriggerFilterRule rule, AppField? field, Func<AppField, string> read, PipelineFilterMode mode)
    {
        if (field is null || mode == PipelineFilterMode.Default || rule.Type == "nested") return null;
        if (mode == PipelineFilterMode.QuickbasePrefilter && IsPipelineSide(rule, field)) return true;

        var op = Op(rule.Operator);
        var category = PipelineFilterEvaluator.GetTypeCategory(field);
        var left = read(field) ?? string.Empty;

        if (IsRegexOperator(op, out var notMatches))
        {
            if (category is not ("TEXT" or "TIME")) return false;
            if (category == "TIME") left = TimeText(left);
            if (string.IsNullOrEmpty(left)) return notMatches;
            bool found;
            try { found = Regex.IsMatch(left, rule.Value ?? string.Empty, RegexOptions.None, RegexTimeout); }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException) { return false; }
            return notMatches ? !found : found;
        }

        if (PipelineFilterEvaluator.IsBetweenOperator(rule.Operator, out var notBetween))
        {
            bool inside;
            if (category == "DATE")
            {
                var start = PipelineFilterEvaluator.BetweenDate(rule.Value, rule.FormatString);
                var end = PipelineFilterEvaluator.BetweenDate(rule.ValueEnd, rule.FormatString);
                inside = PipelineFilterEvaluator.TryParseDateTime(left, out var l)
                    && PipelineFilterEvaluator.TryParseDateTime(start ?? string.Empty, out var s)
                    && PipelineFilterEvaluator.TryParseDateTime(end ?? string.Empty, out var e)
                    && l >= s && l <= e;
            }
            else
            {
                inside = TryNumber(NumberText(field, left), out var l) && TryNumber(rule.Value, out var s) && TryNumber(rule.ValueEnd, out var e)
                    && l >= s && l <= e;
            }
            return notBetween ? !inside : inside;
        }

        if (IsRelativeSpanOperator(op))
        {
            if (category != "DATE" || !TryReadSpan(rule.Value, out var amount, out var unit, out var direction, out var reference)) return false;
            if (!PipelineFilterEvaluator.TryParseDateTime(left, out var value)) return false;
            var anchor = reference ?? UtcNow();
            var past = direction is "past" or "before";
            var limit = Shift(anchor, past ? -amount : amount, unit);
            var more = op == "relative-more-than";
            // more than n ago / before: earlier than the limit; more than n from now / after: later than it. "less than" is the rest of
            // the line beyond the limit (less than 2 days ago: every date after now − 2 days, the future included).
            return past ? (more ? value < limit : value > limit) : (more ? value > limit : value < limit);
        }

        if (category == "DATE" && IsDayOperator(op, out var notOn) && OnDay(rule, field, left) is { } onDay)
            return notOn ? !onDay : onDay;

        if (category == "DATE" && op is "is-after" or "after" or "greater-than" or ">" or "is-before" or "before" or "less-than" or "<"
            && HasTime(rule.Value) && PipelineFilterEvaluator.TryParseDateTime(rule.Value!, out var at))
        {
            if (!PipelineFilterEvaluator.TryParseDateTime(left, out var instant)) return false;
            return op is "is-after" or "after" or "greater-than" or ">" ? instant > at : instant < at;
        }

        if (category == "TIME")
        {
            if (mode == PipelineFilterMode.QuickbasePrefilter && TimeComparison(op))
                return PipelineFilterEvaluator.EvaluateConditionOperator(left, rule.Operator ?? "is", HourText(rule.Value), "TIME");
            return PipelineFilterEvaluator.EvaluateConditionOperator(TimeText(left), rule.Operator ?? "is", rule.Value ?? string.Empty, "TEXT");
        }

        if (IsDuration(field) && category == "NUMBER")
            return PipelineFilterEvaluator.EvaluateConditionOperator(NumberText(field, left), rule.Operator ?? "is", rule.Value ?? string.Empty, "NUMBER");

        if (mode == PipelineFilterMode.QuickbasePrefilter && category == "TEXT" && OrderOperator(op) is { } order)
        {
            var c = PipelineQuickbaseTextOrder.Compare(left, rule.Value);
            return order switch { ">" => c > 0, ">=" => c >= 0, "<" => c < 0, _ => c <= 0 };
        }
        return null;
    }

    private static string? OrderOperator(string op) => op switch
    {
        "greater-than" or ">" => ">",
        "greater-than-or-equals" or "greater-than-or-equal" or ">=" => ">=",
        "less-than" or "<" => "<",
        "less-than-or-equals" or "less-than-or-equal" or "<=" => "<=",
        _ => null
    };

    private static bool TimeComparison(string op) => op is "is" or "equals" or "=" or "is-not" or "not-equals" or "!=" or "greater-than" or ">"
        or "greater-than-or-equals" or ">=" or "less-than" or "<" or "less-than-or-equals" or "<=" or "is-after" or "after" or "is-before"
        or "before" or "is-on-or-after" or "on-or-after" or "is-on-or-before" or "on-or-before";

    private static bool IsDuration(AppField field) => string.Equals(field.TypeCode, "Duration", StringComparison.OrdinalIgnoreCase);

    /// <summary>A Duration (stored in minutes) as Quickbase hands it to a pipeline: milliseconds.</summary>
    private static string NumberText(AppField field, string value)
    {
        if (!IsDuration(field) || !TryNumber(value, out var minutes)) return value;
        return (minutes * 60000m).ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryNumber(string? text, out decimal value) =>
        decimal.TryParse(text?.Trim(), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value);

    /// <summary>A time of day as a Quickbase pipeline sees it: "10:30 AM".</summary>
    public static string TimeText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return PipelineFilterEvaluator.TryParseTimeOfDay(value, out var time)
            ? DateTime.MinValue.Add(time).ToString("hh:mm tt", CultureInfo.InvariantCulture)
            : value;
    }

    /// <summary>"10" in a time rule is 10 o'clock.</summary>
    private static string HourText(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour) && hour is >= 0 and < 24 ? $"{hour:00}:00" : value ?? string.Empty;

    private static bool IsDayOperator(string op, out bool negated)
    {
        negated = op is "is-not" or "not-equals" or "!=" or "is_not";
        return negated || op is "is" or "equals" or "=";
    }

    /// <summary>Quickbase's "is on a date" ([day, zone]) and "is today" ([zone]) — measured on the Filter Matrix, 2026-12-09:
    /// a Date field is its own calendar day, whatever the zone; a Date &amp; Time is the day its instant falls on in the zone.
    /// "is today" is the zone's today. "is on a date" is the day of the given date's UTC midnight in the zone — so in New York
    /// (behind UTC) "2026-12-10" is New York's 9 December, in India (ahead) the 10th, as Quickbase decides it. A blank date is
    /// on no day. Null when the value is not a day (the default comparison then decides).</summary>
    private static bool? OnDay(TriggerFilterRule rule, AppField field, string left)
    {
        var value = rule.Value ?? string.Empty;
        DateTime targetDay;
        TimeZoneInfo zone;
        DateTime? dateOnlyTarget = null;
        if (RelativeFilterDate.IsRelative(value))
        {
            var parts = value.Split('|');
            if (parts.Length != 4 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var days)) return null;
            var offset = parts[1] switch { "today" => 0, "yesterday" => -1, "tomorrow" => 1, "past" => -days, "future" => days, _ => (int?)null };
            if (offset is null) return null;
            zone = Zone(parts[3]);
            targetDay = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(UtcNow(), DateTimeKind.Utc), zone).Date.AddDays(offset.Value);
            dateOnlyTarget = targetDay;
        }
        else
        {
            var day = PipelineFilterEvaluator.BetweenDate(value, rule.FormatString);
            if (string.IsNullOrWhiteSpace(day) || !DateTime.TryParse(day.Trim().Length >= 10 ? day.Trim()[..10] : day.Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var picked) || HasTime(value) && !IsMidnight(day)) return null;
            zone = Zone(rule.TimeZone);
            dateOnlyTarget = picked.Date;
            targetDay = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(picked.Date, DateTimeKind.Utc), zone).Date;
        }

        if (string.IsNullOrWhiteSpace(left)) return false;
        if (!HasClock(field))
            return TryDay(left, out var recordDay) && recordDay == dateOnlyTarget;
        if (!PipelineFilterEvaluator.TryParseDateTime(left, out var instant)) return false;
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(instant.ToUniversalTime(), DateTimeKind.Utc), zone).Date == targetDay;
    }

    private static bool IsMidnight(string value) => Regex.IsMatch(value, @"[T ]00:00(:00(\.0+)?)?(Z|[+-]00:?00)?$");

    /// <summary>A Date &amp; Time (an instant) rather than a calendar day.</summary>
    private static bool HasClock(AppField field) =>
        field.TypeCode is "DateTime" or "Date_Time" or "Timestamp" or "Formula_DateTime"
        || field.IsSystem && field.Fid is 1 or 2;

    private static bool TryDay(string text, out DateTime day)
    {
        day = default;
        var t = text.Trim();
        if (t.Length >= 10 && DateTime.TryParseExact(t[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return true;
        if (!PipelineFilterEvaluator.TryParseDateTime(t, out var parsed)) return false;
        day = parsed.Date;
        return true;
    }

    private static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    private static bool HasTime(string? value) => !string.IsNullOrWhiteSpace(value) && Regex.IsMatch(value, @"\d{1,2}:\d{2}");

    /// <summary><c>@relative-span|n|unit|past|future|before|after|reference date</c>.</summary>
    public static bool TryReadSpan(string? value, out decimal amount, out string unit, out string direction, out DateTime? reference)
    {
        amount = 0; unit = direction = string.Empty; reference = null;
        if (value is null || !value.StartsWith(RelativeSpanPrefix, StringComparison.Ordinal)) return false;
        var parts = value.Split('|');
        if (parts.Length < 4 || !TryNumber(parts[1], out amount)) return false;
        unit = parts[2].Trim().ToLowerInvariant().TrimEnd('s');
        direction = parts[3].Trim().ToLowerInvariant();
        if (unit is not ("minute" or "hour" or "day" or "week" or "month" or "year")) return false;
        if (direction is not ("past" or "future" or "before" or "after")) return false;
        if (direction is "before" or "after")
        {
            if (parts.Length < 5 || !PipelineFilterEvaluator.TryParseDateTime(parts[4], out var r)) return false;
            reference = r;
        }
        return true;
    }

    private static DateTime Shift(DateTime anchor, decimal amount, string unit) => unit switch
    {
        "minute" => anchor.AddMinutes((double)amount),
        "hour" => anchor.AddHours((double)amount),
        "day" => anchor.AddDays((double)amount),
        "week" => anchor.AddDays((double)amount * 7),
        "month" => anchor.AddMonths((int)amount),
        _ => anchor.AddYears((int)amount)
    };
}
