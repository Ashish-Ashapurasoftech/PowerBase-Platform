using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// Record-trigger filters against real Quickbase results: app "Test", table "Filter Matrix", one trigger pipeline per rule, 2026-12-09.
/// Each case lists the records Quickbase let through (full) and, where it matters, the records that got a run at all (prefilter:
/// the run of a record that passes the prefilter but not the filter is "Discarded due to filter conditions").
/// </summary>
[Collection("PipelineQuickbaseClock")]
public class PipelineQuickbaseTriggerFilterTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 9, 11, 26, 24, DateTimeKind.Utc);

    public PipelineQuickbaseTriggerFilterTests() => PipelineQuickbaseTriggerFilter.UtcNow = () => Now;
    public void Dispose() => PipelineQuickbaseTriggerFilter.UtcNow = () => DateTime.UtcNow;

    private static readonly List<AppField> Fields = new()
    {
        F(7, "TextVal", "Text"), F(8, "NumVal", "Numeric"), F(9, "CurVal", "Currency"), F(10, "PctVal", "Percent"),
        F(12, "DateVal", "Date"), F(13, "DateTimeVal", "DateTime"), F(14, "TimeVal", "Time"), F(15, "CheckVal", "Checkbox"),
        F(16, "ChoiceVal", "SingleSelect"), F(19, "EmailVal", "Email"), F(22, "DurVal", "Duration")
    };

    private static AppField F(int fid, string name, string type) => new() { Id = 1000 + fid, Fid = fid, Name = name, Label = name, TypeCode = type };

    private static Dictionary<long, object?> R(string? text = null, object? num = null, object? cur = null, object? pct = null, string? date = null,
        string? dt = null, string? time = null, bool chk = false, string? choice = null, string? email = null, object? dur = null) => new()
    {
        [7] = text, [8] = num, [9] = cur, [10] = pct, [12] = date, [13] = dt, [14] = time, [15] = chk, [16] = choice, [19] = email, [22] = dur
    };

    // Batch 3 (records S01..S13, added 2026-12-09T11:26:24Z).
    private static readonly Dictionary<long, object?>[] S =
    {
        R(),
        R("abc", 7, 4, 40, "2026-12-01", "2026-12-09T01:26:24Z", "14:30:00", true, "Red", "a@x.com"),
        R("ab mid yz", 5, 3, 50, "2026-12-02", "2026-12-09T07:26:24Z", "09:00:00", email: "b@x.org"),
        R("ABC", 3, 5, 60, "2026-12-06", "2026-12-09T11:06:24Z", "10:30:00"),
        R("Xmid", 8, 5.01m, date: "2026-12-07", dt: "2026-12-09T10:46:24Z"),
        R("55", 5.5m, 2.99m, date: "2026-12-08", dt: "2026-12-09T23:30:00Z"),
        R("abcd", -1, date: "2026-12-09", dt: "2026-12-10T00:30:00Z"),
        R("zz yz", 50, date: "2026-12-10", dt: "2026-12-09T12:00:00Z"),
        R("ab", 4.9m, date: "2026-12-11", dt: "2026-12-09T12:00:01Z"),
        R("mid", 6, date: "2026-12-12", dt: "2026-12-08T23:59:00Z"),
        R(num: 10, date: "2026-11-09", dt: "2026-12-11T00:00:00Z"),
        R("5x", 3, date: "2026-11-10"),
        R(num: 8, date: "2026-12-15")
    };

    // Batch 1 (records R01..R10).
    private static readonly Dictionary<long, object?>[] B1 =
    {
        R(),
        R("abc", 7, 7, 75, "2026-12-09", "2026-12-09T04:30:00Z", "10:30:00", true, "Red", "a@example.com", 120),
        R("ab mid yz", 5, 5, 50, "2026-12-05", "2026-12-08T23:00:00Z", "09:15:00", false, "Green", "b@example.org", 1000m / 60000m),
        R("5", 3, 3.5m, 25, "2026-12-10", "2026-12-10T05:00:00Z", "10:00:00", false, "Blue", "x@test.com"),
        R("ABC", 8, date: "2026-12-01", dt: "2026-12-01T00:00:00Z"),
        R("7", 10, date: "2026-12-07"),
        R("aXc", 0, date: "2026-11-01"),
        R("test 7", -2, date: "2026-12-08", dt: "2026-12-09T20:00:00Z"),
        R(" 8 ", 5.0001m, choice: "red"),
        R("Abd mid", 5.5m, date: "2026-12-11")
    };

    private static string Passing(Dictionary<long, object?>[] records, string field, string op, string? value, string? valueEnd, PipelineFilterMode mode)
    {
        var rule = new TriggerFilterRule { Field = field, Operator = op, Value = value, ValueEnd = valueEnd };
        var group = new TriggerFilterGroup { LogicalOp = "AND", Rules = new() { rule } };
        return string.Join(",", Enumerable.Range(0, records.Length)
            .Where(i => PipelineFilterEvaluator.EvaluateGroup(group, records[i], Fields, mode: mode))
            .Select(i => (i + 1).ToString()));
    }

    [Theory]
    [InlineData("fid_8", "greater_than", "5", null, "2,5,6,8,10,11,13")]
    [InlineData("fid_8", "less_than", "5", null, "4,7,9,12")]
    [InlineData("fid_7", "contains", "mid", null, "3,5,10")]
    [InlineData("fid_7", "ends-with", "yz", null, "3,8")]
    [InlineData("fid_7", "not-ends-with", "yz", null, "1,2,4,5,6,7,9,10,11,12,13")]
    [InlineData("fid_7", "starts-with", "ab", null, "2,3,4,7,9")]
    [InlineData("fid_7", "is", "abc", null, "2,4")]
    [InlineData("fid_8", "is-not-empty", "", null, "2,3,4,5,6,7,8,9,10,11,12,13")]
    [InlineData("fid_15", "is_true", "", null, "2")]
    [InlineData("fid_16", "is", "Red", null, "2")]
    [InlineData("fid_12", "is-after", "2026-12-09", null, "8,9,10,13")]
    [InlineData("fid_12", "relative-more-than", "@relative-span|1|weeks|past", null, "2,3,11,12")]
    [InlineData("fid_12", "relative-less-than", "@relative-span|3|days|future", null, "2,3,4,5,6,7,8,9,10,11,12")]
    [InlineData("fid_12", "relative-more-than", "@relative-span|2|days|future", null, "10,13")]
    [InlineData("fid_13", "relative-more-than", "@relative-span|5|hours|past", null, "2,10")]
    [InlineData("fid_12", "relative-more-than", "@relative-span|1|months|past", null, "11")]
    [InlineData("fid_12", "relative-more-than", "@relative-span|2|days|before|2026-12-09", null, "2,3,4,11,12")]
    [InlineData("fid_12", "relative-less-than", "@relative-span|2|days|after|2026-12-09", null, "2,3,4,5,6,7,8,11,12")]
    [InlineData("fid_13", "relative-less-than", "@relative-span|30|minutes|past", null, "4,6,7,8,9,11")]
    [InlineData("fid_13", "between", "2026-12-09", "2026-12-10", "2,3,4,5,6,8,9")]
    [InlineData("fid_13", "is-after", "2026-12-09T12:00:00", null, "6,7,9,11")]
    [InlineData("fid_7", "matches-regex", "mid", null, "3,5,10")]
    [InlineData("fid_7", "matches-regex", "(?i)^abc$", null, "2,4")]
    [InlineData("fid_8", "matches-regex", "^5", null, "")]
    [InlineData("fid_10", "less_than", "50", null, "2")]
    [InlineData("fid_9", "between", "3", "5", "2,3,4")]
    [InlineData("fid_19", "ends-with", ".com", null, "2")]
    [InlineData("fid_8", "not-between", "3", "8", "1,7,8,11")]
    [InlineData("fid_14", "greater_than", "10", null, "")]
    [InlineData("fid_14", "contains", "AM", null, "3,4")]
    public void Batch3_PassesTheRecordsQuickbasePassed(string field, string op, string? value, string? valueEnd, string expected)
    {
        Passing(S, field, op, value, valueEnd, PipelineFilterMode.QuickbaseTrigger).Should().Be(expected);
    }

    [Theory]
    [InlineData("fid_7", "greater_than", "5", null, "6")]
    [InlineData("fid_7", "less_than", "5", null, "")]
    [InlineData("fid_7", "is", "5", null, "4")]
    [InlineData("fid_7", "matches-regex", "^a.c$", null, "2,7")]
    [InlineData("fid_7", "not-matches-regex", "^a.c$", null, "1,3,4,5,6,8,9,10")]
    [InlineData("fid_7", "not-starts-with", "ab", null, "1,4,6,7,8,9")]
    [InlineData("fid_8", "between", "3", "8", "2,3,4,5,9,10")]
    [InlineData("fid_8", "is-not", "5", null, "1,2,4,5,6,7,8,9,10")]
    [InlineData("fid_10", "greater_than", "50", null, "2")]
    [InlineData("fid_22", "greater_than", "1", null, "2,3")]
    [InlineData("fid_12", "is", "2026-12-09", null, "2")]
    [InlineData("fid_12", "is-before", "2026-12-09", null, "3,5,6,7,8")]
    [InlineData("fid_12", "between", "2026-12-01", "2026-12-09", "2,3,5,6,8")]
    [InlineData("fid_12", "not-between", "2026-12-01", "2026-12-09", "1,4,7,9,10")]
    [InlineData("fid_12", "relative-more-than", "@relative-span|2|days|past", null, "3,5,6,7")]
    [InlineData("fid_12", "relative-less-than", "@relative-span|2|days|past", null, "2,4,8,10")]
    [InlineData("fid_12", "is-empty", "", null, "1,9")]
    [InlineData("fid_13", "is-after", "2026-12-09", null, "4")]
    [InlineData("fid_13", "is-before", "2026-12-09", null, "3,5")]
    [InlineData("fid_13", "is", "@relative-date|today|0|Asia/Kolkata", null, "2,3")]
    [InlineData("fid_14", "is", "10:30", null, "")]
    [InlineData("fid_14", "starts-with", "10", null, "2,4")]
    [InlineData("fid_15", "is_false", "", null, "1,3,4,5,6,7,8,9,10")]
    [InlineData("fid_16", "is", "Red", null, "2,9")]
    [InlineData("fid_16", "contains", "re", null, "2,3,9")]
    [InlineData("fid_19", "contains", "example", null, "2,3")]
    public void Batch1_PassesTheRecordsQuickbasePassed(string field, string op, string? value, string? valueEnd, string expected)
    {
        PipelineQuickbaseTriggerFilter.UtcNow = () => new DateTime(2026, 12, 9, 10, 28, 0, DateTimeKind.Utc);
        Passing(B1, field, op, value, valueEnd, PipelineFilterMode.QuickbaseTrigger).Should().Be(expected);
    }

    // Which records got a run at all (passed + discarded) on Quickbase.
    [Theory]
    [InlineData("fid_7", "ends-with", "yz", null, "1,2,3,4,5,6,7,8,9,10,11,12,13")]
    [InlineData("fid_8", "greater_than", "5", null, "2,5,6,8,10,11,13")]
    [InlineData("fid_12", "relative-more-than", "@relative-span|1|weeks|past", null, "1,2,3,4,5,6,7,8,9,10,11,12,13")]
    [InlineData("fid_14", "greater_than", "10", null, "2,4")]
    [InlineData("fid_7", "contains", "mid", null, "3,5,10")]
    public void Batch3_RunsOnlyWhereQuickbaseMadeARun(string field, string op, string? value, string? valueEnd, string expected)
    {
        Passing(S, field, op, value, valueEnd, PipelineFilterMode.QuickbasePrefilter).Should().Be(expected);
    }

    [Theory]
    [InlineData("fid_7", "greater_than", "5", null, "2,3,5,6,7,8,10")]
    [InlineData("fid_7", "less_than", "5", null, "1,9")]
    [InlineData("fid_14", "is", "10:30", null, "2")]
    public void Batch1_RunsOnlyWhereQuickbaseMadeARun(string field, string op, string? value, string? valueEnd, string expected)
    {
        Passing(B1, field, op, value, valueEnd, PipelineFilterMode.QuickbasePrefilter).Should().Be(expected);
    }

    [Fact]
    public void OrGroups_AndRules_AsQuickbase()
    {
        var or = new List<TriggerFilterGroup>
        {
            new() { LogicalOp = "AND", Rules = new() { new() { Field = "fid_8", Operator = "greater_than", Value = "5" } } },
            new() { LogicalOp = "AND", Rules = new() { new() { Field = "fid_7", Operator = "contains", Value = "mid" } } }
        };
        var and = new TriggerFilterGroup { LogicalOp = "AND", Rules = new() { new() { Field = "fid_8", Operator = "greater_than", Value = "5" }, new() { Field = "fid_7", Operator = "starts-with", Value = "ab" } } };
        string Pass(Func<Dictionary<long, object?>, bool> f) => string.Join(",", Enumerable.Range(0, S.Length).Where(i => f(S[i])).Select(i => (i + 1).ToString()));
        Pass(r => or.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, r, Fields, mode: PipelineFilterMode.QuickbaseTrigger))).Should().Be("2,3,5,6,8,10,11,13");
        Pass(r => PipelineFilterEvaluator.EvaluateGroup(and, r, Fields, mode: PipelineFilterMode.QuickbaseTrigger)).Should().Be("2");
    }

    // "is on a date" / "is today" with a timezone (Filter Matrix, pipelines "TZE …", 2026-12-09). Records: [date & time, date].
    private static Dictionary<long, object?>[] Tz(params (string? Dt, string? Date)[] rows) => rows.Select(r => R(date: r.Date, dt: r.Dt)).ToArray();

    private static readonly Dictionary<long, object?>[] TzF = Tz(("2026-12-10T03:00:00Z", "2026-12-10"), ("2026-12-10T06:00:00Z", "2026-12-09"),
        ("2026-12-09T20:00:00Z", "2026-12-11"), ("2026-12-11T04:59:00Z", null), ("2026-12-11T05:00:00Z", "2026-12-10"), (null, "2026-12-10"),
        ("2026-12-09T12:10:10Z", "2026-12-09"), ("2026-12-08T23:10:10Z", "2026-12-08"));
    private static readonly Dictionary<long, object?>[] TzG = Tz(("2026-12-10T03:00:00Z", "2026-12-10"), ("2026-12-10T06:00:00Z", "2026-12-09"),
        ("2026-12-09T20:00:00Z", "2026-12-11"), ("2026-12-11T04:59:00Z", null), ("2026-12-11T05:00:00Z", "2026-12-10"), (null, "2026-12-10"),
        ("2026-12-10T18:29:00Z", "2026-12-09"), ("2026-12-10T18:30:00Z", "2026-12-08"), ("2026-12-09T18:29:00Z", null));
    private static readonly Dictionary<long, object?>[] TzH = Tz(("2026-12-09T12:00:00Z", "2026-12-09"), ("2026-12-09T20:00:00Z", "2026-12-10"),
        ("2026-12-08T20:00:00Z", "2026-12-08"), (null, null), ("2026-12-09T04:00:00Z", "2026-12-11"));

    [Theory]
    //        batch, now (UTC),              field,   op,       value,                                        zone,                 passes,          runs
    [InlineData("F", "2026-12-09T12:10:10Z", "fid_13", "is", "2026-12-09", "Europe/London", "3,7", "1,2,3,4,5,6,7,8")]
    [InlineData("F", "2026-12-09T12:10:10Z", "fid_12", "is", "2026-12-10", "America/New_York", "1,5,6", "1,2,3,4,5,6,7,8")]
    [InlineData("F", "2026-12-09T12:10:10Z", "fid_12", "is", "2026-12-10", "Pacific/Kiritimati", "1,5,6", "1,2,3,4,5,6,7,8")]
    [InlineData("F", "2026-12-09T12:10:10Z", "fid_13", "is", "@relative-date|today|0|America/New_York", null, "1,3,7", "1,3,7")]
    [InlineData("F", "2026-12-09T12:10:10Z", "fid_12", "is", "@relative-date|today|0|Pacific/Kiritimati", null, "1,5,6", "1,5,6")]
    [InlineData("F", "2026-12-09T12:10:10Z", "fid_13", "is", "@relative-date|today|0|Pacific/Kiritimati", null, "1,2,3,7", "1,2,3,7")]
    [InlineData("G", "2026-12-09T12:14:13Z", "fid_13", "is", "2026-12-10", "America/New_York", "1,3,9", "1,2,3,4,5,6,7,8,9")]
    [InlineData("G", "2026-12-09T12:14:13Z", "fid_13", "is", "2026-12-10", "Asia/Calcutta", "1,2,3,7", "1,2,3,4,5,6,7,8,9")]
    [InlineData("G", "2026-12-09T12:14:13Z", "fid_13", "is-not", "2026-12-10", "America/New_York", "2,4,5,6,7,8", "1,2,3,4,5,6,7,8,9")]
    [InlineData("G", "2026-12-09T12:14:13Z", "fid_12", "is-not", "2026-12-10", "Asia/Calcutta", "2,3,4,7,8,9", "1,2,3,4,5,6,7,8,9")]
    [InlineData("H", "2026-12-09T12:16:12Z", "fid_12", "is", "@relative-date|today|0|America/New_York", null, "1", "1")]
    [InlineData("H", "2026-12-09T12:16:12Z", "fid_12", "is-not", "@relative-date|today|0|America/New_York", null, "2,3,4,5", "1,2,3,4,5")]
    [InlineData("H", "2026-12-09T12:16:12Z", "fid_13", "is-not", "@relative-date|today|0|Asia/Calcutta", null, "2,4", "1,2,3,4,5")]
    [InlineData("H", "2026-12-09T12:16:12Z", "fid_12", "is", "@relative-date|today|0|Asia/Calcutta", null, "1", "1")]
    public void OnDateAndToday_WithTimezone_AsQuickbase(string batch, string now, string field, string op, string value, string? zone, string passes, string runs)
    {
        PipelineQuickbaseTriggerFilter.UtcNow = () => DateTime.Parse(now, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var records = batch switch { "F" => TzF, "G" => TzG, _ => TzH };
        var rule = new TriggerFilterRule { Field = field, Operator = op, Value = value, TimeZone = zone };
        var group = new TriggerFilterGroup { LogicalOp = "AND", Rules = new() { rule } };
        string Pass(PipelineFilterMode mode) => string.Join(",", Enumerable.Range(0, records.Length)
            .Where(i => PipelineFilterEvaluator.EvaluateGroup(group, records[i], Fields, mode: mode)).Select(i => (i + 1).ToString()));

        Pass(PipelineFilterMode.QuickbaseTrigger).Should().Be(passes);
        Pass(PipelineFilterMode.QuickbasePrefilter).Should().Be(runs);
    }
}
