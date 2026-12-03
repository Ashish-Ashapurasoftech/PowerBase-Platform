using System.Text.Json;
using ClosedXML.Excel;
using FluentAssertions;
using PowerBase.Application.QbMigration;
using PowerBase.Infrastructure.QbMigration;
using static PowerBase.QbMigration.Tests.TestData;

namespace PowerBase.QbMigration.Tests;

/// <summary>Gate 6: comparing computed values and classifying the differences. No QuickBase or PowerBase calls.</summary>
public class QbComputedCheckTests
{
    private static JsonElement Missing => default;

    [Theory]
    [InlineData("numeric", "0.0166666666667", "0.0167")]      // PowerBase keeps 4 decimals
    [InlineData("numeric", "12.5", "\"12.5000\"")]           // a number sent as text
    [InlineData("numeric", "7.000000000000001", "7")]
    [InlineData("currency", "1234567.891", "1234567.8910")]
    [InlineData("percent", "0.75", "0.75")]
    [InlineData("percent", "0.75", "75")]                     // PowerBase percent as a whole number
    [InlineData("duration", "3600000", "60")]                 // QuickBase ms, PowerBase minutes
    [InlineData("date", "\"2026-01-02\"", "\"2026-01-02T00:00:00\"")]
    [InlineData("timestamp", "\"2026-01-02T10:15:30Z\"", "\"2026-01-02T10:15:30\"")]
    [InlineData("timestamp", "\"2026-01-02T10:15:30.000Z\"", "\"2026-01-02T10:15:30Z\"")]
    [InlineData("checkbox", "false", "null")]                 // PowerBase's empty checkbox is unchecked
    [InlineData("checkbox", "true", "1")]
    [InlineData("text", "\"ClientWeek - 12 \"", "\"ClientWeek - 12\"")]
    [InlineData("text", "\"\"", "null")]                      // empty == null
    [InlineData("text", "null", "\"   \"")]
    [InlineData("timeofday", "\"09:30:00\"", "\"09:30\"")]
    [InlineData("multitext", "[\"b\",\"a\"]", "[\"a\",\"b\"]")]
    public void Same_values(string type, string qb, string pb) => QbComputedCheck.Same(type, J(qb), J(pb)).Should().BeTrue();

    [Theory]
    [InlineData("numeric", "1.234", "1.23")]
    [InlineData("numeric", "0.0166666666667", "0.0166")]
    [InlineData("numeric", "5", "null")]
    [InlineData("numeric", "0", "null")]                       // zero is a value, not empty
    [InlineData("date", "\"2026-01-02\"", "\"2026-01-03\"")]
    [InlineData("timestamp", "\"2026-01-02T10:15:30Z\"", "\"2026-01-02T10:15:31Z\"")]
    [InlineData("checkbox", "true", "false")]
    [InlineData("checkbox", "true", "null")]
    [InlineData("text", "\"abc\"", "\"ABC\"")]
    [InlineData("text", "\"abc\"", "null")]
    [InlineData("percent", "0.75", "7.5")]
    public void Different_values(string type, string qb, string pb) => QbComputedCheck.Same(type, J(qb), J(pb)).Should().BeFalse();

    [Fact]
    public void A_value_PowerBase_did_not_return_is_empty() =>
        QbComputedCheck.Same("text", J("\"x\""), Missing).Should().BeFalse();

    private static QbComputedCheck.Record Rec(long id, Dictionary<int, string> qb, Dictionary<int, string>? pb) =>
        new(id, qb.ToDictionary(kv => kv.Key, kv => J(kv.Value)), pb?.ToDictionary(kv => kv.Key, kv => J(kv.Value)));

    [Fact]
    public void A_broken_formula_is_reported_once_and_matching_lookups_not_at_all()
    {
        // Sessions (run 10, app 9): Gap (48) saved broken; Last Session Before Me (51) is a lookup that matches.
        var fields = new List<QbComputedCheck.Field>
        {
            new(48, "Gap", "numeric", Broken: true, Hide: false),
            new(51, "Last Session Before Me (Past 2 Weeks)", "date", Broken: false, Hide: false),
        };
        var records = Enumerable.Range(1, 5).Select(i => Rec(i,
            new() { [48] = "3", [51] = "\"2026-11-01\"" },
            new() { [48] = "null", [51] = "\"2026-11-01T00:00:00\"" })).ToList();

        var r = QbComputedCheck.Check(fields, records);

        r.Issues.Select(i => i.Code).Should().Equal(QbComputedCheck.Summary, QbComputedCheck.FormulaBroken);
        var broken = r.Issues[1];
        broken.QbFid.Should().Be(48);
        broken.QbRecordId.Should().Be(1);
        broken.Message.Should().Contain("5 of 5 sampled records differ").And.Contain("FORMULA_SAVED_BROKEN");
        r.Mismatches.Should().Be(5);
        r.FieldsDiffering.Should().Be(1);
        r.BrokenFields.Should().Be(1);
        r.Issues[0].Severity.Should().Be("info");
    }

    [Fact]
    public void A_broken_formula_that_happens_to_match_is_still_listed()
    {
        var r = QbComputedCheck.Check([new(64, "# of Denials", "numeric", true, false)], [Rec(7, new() { [64] = "0" }, new() { [64] = "0" })]);
        r.Issues.Should().ContainSingle(i => i.Code == QbComputedCheck.FormulaBroken)
            .Which.Message.Should().Contain("0 of 1 sampled records differ from QuickBase.");
        r.Mismatches.Should().Be(0);
    }

    [Fact]
    public void A_difference_names_field_values_and_record()
    {
        var r = QbComputedCheck.Check([new(70, "Total", "currency", false, false)], [Rec(42, new() { [70] = "10.5" }, new() { [70] = "11" })]);
        var issue = r.Issues.Single(i => i.Code == QbComputedCheck.Mismatch);
        issue.Message.Should().Be("'Total': QuickBase '10.5', PowerBase '11'.");
        issue.QbRecordId.Should().Be(42);
        issue.QbFid.Should().Be(70);
        issue.Severity.Should().Be("warning");
    }

    [Fact]
    public void Encrypted_values_are_never_shown()
    {
        var r = QbComputedCheck.Check([new(70, "SSN lookup", "text", false, Hide: true)],
            [Rec(1, new() { [70] = "\"123-45-6789\"" }, new() { [70] = "\"999-99-9999\"" }), Rec(2, new() { [70] = "\"123-45-6789\"" }, new() { [70] = "null" })]);
        var messages = r.Issues.Where(i => i.Code == QbComputedCheck.Mismatch).Select(i => i.Message).ToList();
        messages.Should().HaveCount(2).And.OnlyContain(m => !m.Contains("123") && !m.Contains("999"));
        messages[1].Should().Contain("QuickBase has a value, PowerBase is empty");
    }

    [Fact]
    public void Differences_are_capped_per_table()
    {
        var records = Enumerable.Range(1, 30).Select(i => Rec(i, new() { [9] = "1" }, new() { [9] = "2" })).ToList();
        var r = QbComputedCheck.Check([new(9, "N", "numeric", false, false)], records, cap: 10);
        r.Issues.Count(i => i.Code == QbComputedCheck.Mismatch).Should().Be(10);
        r.Issues.Last().Code.Should().Be(QbComputedCheck.TooMany);
        r.Mismatches.Should().Be(30);
    }

    [Fact]
    public void A_field_PowerBase_never_returns_is_listed_once()
    {
        var records = Enumerable.Range(1, 3).Select(i => Rec(i, new() { [9] = "1", [10] = "\"a\"" }, new() { [10] = "\"a\"" })).ToList();
        var r = QbComputedCheck.Check([new(9, "N", "numeric", false, false), new(10, "T", "text", false, false)], records);
        r.Issues.Select(i => i.Code).Should().Equal(QbComputedCheck.Summary, QbComputedCheck.NotReturned);
        r.Issues[1].QbFid.Should().Be(9);
    }

    [Fact]
    public void A_record_PowerBase_does_not_have_is_counted()
    {
        var r = QbComputedCheck.Check([new(9, "N", "numeric", false, false)], [Rec(5, new() { [9] = "1" }, null), Rec(6, new() { [9] = "1" }, new() { [9] = "1" })]);
        r.MissingRecords.Should().Be(1);
        r.Issues.Should().ContainSingle(i => i.Code == QbComputedCheck.MissingRecord).Which.QbRecordId.Should().Be(5);
        r.Passed.Should().BeFalse();
    }

    [Fact]
    public void No_computed_fields_gives_an_empty_pass()
    {
        var r = QbComputedCheck.Check([], []);
        r.Fields.Should().Be(0);
        r.Passed.Should().BeTrue();
    }

    [Theory]
    [InlineData("Formula_Url", null)]
    [InlineData("FormulaUrl", null)]
    [InlineData("ActionButton", null)]
    [InlineData("ActionButton_Data", null)]
    [InlineData("ReportLink", null)]
    [InlineData("Lookup", """{"referenceFid":7,"sourceTypeCode":"Formula_Url"}""")]
    [InlineData("Formula_Bool", """{"expression":"Contains(UserRoles(\"ID\"), 12)"}""")]
    [InlineData("Formula_Text", """{"Expression":"If([Owner] = User(), \"me\", \"\")"}""")]
    [InlineData("Formula_DateTime", """{"expression":"Now()"}""")]
    public void Links_buttons_and_reader_dependent_formulas_are_not_comparable(string pbType, string? settings) =>
        QbComputedCheck.Classify(5, "F", "url", pbType, settings, broken: false, hide: false).Kind.Should().Be(QbComputedCheck.FieldKind.NotComparable);

    [Theory]
    [InlineData("Formula_Number", """{"expression":"[a] / [b]"}""", QbComputedCheck.FieldKind.Compare)]
    [InlineData("Formula_Text", """{"expression":"ToText([User Name])"}""", QbComputedCheck.FieldKind.Compare)] // a field named User... is not User()
    [InlineData("Formula_RichText", """{"expression":"\"<b>\" & [x] & \"</b>\""}""", QbComputedCheck.FieldKind.Compare)]
    [InlineData("Summary", null, QbComputedCheck.FieldKind.Compare)]
    [InlineData("Lookup", """{"referenceFid":7,"sourceTypeCode":"Date"}""", QbComputedCheck.FieldKind.Compare)]
    [InlineData("Percent", null, QbComputedCheck.FieldKind.NotLoaded)]
    [InlineData("Reference", null, QbComputedCheck.FieldKind.NotLoaded)]
    [InlineData("Text", null, QbComputedCheck.FieldKind.NotLoaded)]
    public void Field_kinds(string pbType, string? settings, QbComputedCheck.FieldKind kind) =>
        QbComputedCheck.Classify(5, "F", "numeric", pbType, settings, false, false).Kind.Should().Be(kind);

    [Fact]
    public void A_broken_formula_stays_broken_whatever_its_type() =>
        QbComputedCheck.Classify(48, "Gap", "url", "Formula_Url", null, broken: true, false).Kind.Should().Be(QbComputedCheck.FieldKind.Compare);

    [Fact]
    public void Not_comparable_fields_are_listed_once_and_not_compared()
    {
        var f = QbComputedCheck.Classify(30, "Add Note", "url", "Formula_Url", null, false, false);
        var r = QbComputedCheck.Check([f], [Rec(1, new() { [30] = "\"https://x.quickbase.com/db/a\"" }, new())]);
        r.Issues.Select(i => i.Code).Should().Equal(QbComputedCheck.Summary, QbComputedCheck.NotComparable);
        r.Issues[1].Severity.Should().Be("info");
        r.Mismatches.Should().Be(0);
        r.NotComparableFields.Should().Be(1);
        r.Passed.Should().BeTrue();
    }

    [Fact]
    public void A_stored_PowerBase_field_QuickBase_computes_is_one_not_loaded_issue()
    {
        var f = QbComputedCheck.Classify(90, "PSR Utilization", "percent", "Percent", null, false, false);
        var records = Enumerable.Range(1, 4).Select(i => Rec(i, new() { [90] = "0.5" }, new() { [90] = "null" })).ToList();
        var r = QbComputedCheck.Check([f], records);
        var issue = r.Issues.Should().ContainSingle(i => i.Code == QbComputedCheck.NotLoaded).Subject;
        issue.Message.Should().Contain("PowerBase stores it (Percent)").And.Contain("4 of 4 sampled records differ (4 have a QuickBase value)");
        r.Issues.Should().NotContain(i => i.Code == QbComputedCheck.Mismatch);
        r.NotLoadedFields.Should().Be(1);
    }

    [Fact]
    public void An_empty_lookup_with_an_empty_reference_says_so()
    {
        var f = QbComputedCheck.Classify(51, "Client Name", "text", "Lookup", """{"referenceFid":7}""", false, false);
        var r = QbComputedCheck.Check([f], [Rec(1, new() { [51] = "\"A\"" }, new() { [51] = "null", [7] = "null" }),
                                           Rec(2, new() { [51] = "\"A\"" }, new() { [51] = "null", [7] = "12" })]);
        var messages = r.Issues.Where(i => i.Code == QbComputedCheck.Mismatch).Select(i => i.Message).ToList();
        messages[0].Should().EndWith("(its reference field 7 is empty in PowerBase).");
        messages[1].Should().NotContain("reference field");
    }

    [Theory]
    [InlineData("\"<a href='https://x.quickbase.com/db/a?a=API_GenAddRecordForm'>Create&nbsp;Task</a>\"", "\"<a href=\\\"/apps/9/add\\\" class=\\\"btn\\\">Create Task</a>\"")]
    [InlineData("\"<b>Late</b>\"", "\"Late\"")]
    [InlineData("\"<div></div>\"", "null")]
    public void Rich_text_is_compared_by_its_visible_text(string qb, string pb) => QbComputedCheck.Same("rich-text", J(qb), J(pb)).Should().BeTrue();

    [Fact]
    public void Rich_text_with_different_words_differs() =>
        QbComputedCheck.Same("rich-text", J("\"<b>Late</b>\""), J("\"<b>On time</b>\"")).Should().BeFalse();

    [Theory]
    [InlineData("7200000", "2")]   // hours
    [InlineData("86400000", "1")]  // days
    [InlineData("90000", "90")]    // seconds
    public void Durations_in_other_units_match(string qb, string pb) => QbComputedCheck.Same("duration", J(qb), J(pb)).Should().BeTrue();

    [Fact]
    public void Sample_targets_spread_over_the_range_with_both_ends()
    {
        QbComputedCheck.SpreadTargets(1, 101, 5).Should().Equal(1, 26, 51, 76, 101);
        QbComputedCheck.SpreadTargets(10, 12, 50).Should().Equal(10, 11, 12);
        QbComputedCheck.SpreadTargets(7, 7, 50).Should().Equal(7);
        QbComputedCheck.SpreadTargets(5, 1, 50).Should().BeEmpty();
        QbComputedCheck.SpreadTargets(1, 1_000_000, 50).Should().HaveCount(50).And.BeInAscendingOrder();
    }

    [Fact]
    public void QuickBase_query_names_each_record() =>
        QbComputedCheck.WhereRecordIds([3, 1000]).Should().Be("{3.EX.3}OR{3.EX.1000}");

    [Fact]
    public void PowerBase_record_fields_are_read_by_fid()
    {
        var fields = QbmPowerBaseApi.ParseFields("""{"data":{"id":"x","fields":{"48":1.5,"51":"2026-11-01","name":"n"}},"meta":{}}""");
        fields.Keys.Should().BeEquivalentTo([48, 51]);
        fields[48].GetDecimal().Should().Be(1.5m);
        FluentActions.Invoking(() => QbmPowerBaseApi.ParseFields("""{"error":{"code":"X"}}""")).Should().Throw<InvalidOperationException>();
    }
}

public class QbComputedReportTests
{
    private static readonly DateTime First = new(2026, 12, 3, 9, 0, 0), Second = new(2026, 12, 3, 11, 0, 0);

    private static QbmReport.Issue Issue(long id, string code, DateTime on, long map = 1, int? fid = null, long? record = null, string message = "'Gap': m") =>
        new(id, 10, map, "q1", "Sessions", null, record, fid, code == QbComputedCheck.Summary ? "info" : "warning", code, message, on);

    [Fact]
    public void Only_the_latest_gate6_check_of_a_table_is_current()
    {
        var issues = new[]
        {
            Issue(1, QbComputedCheck.Summary, First), Issue(2, QbComputedCheck.Mismatch, First, fid: 70, record: 1),
            Issue(3, QbComputedCheck.Summary, Second), Issue(4, QbComputedCheck.FormulaBroken, Second, fid: 48),
            Issue(5, QbComputedCheck.Summary, First, map: 2),
        };
        QbmReportRules.CurrentGate6(issues).Select(i => i.Id).Should().Equal(3, 4, 5);

        var latest = QbmReportRules.Gate6Latest(issues);
        QbmReportRules.StateOf(issues[1], new Dictionary<long, QbmReport.Table>(), new HashSet<string>(), latest).State.Should().Be(QbmReportRules.Superseded);
        QbmReportRules.StateOf(issues[3], new Dictionary<long, QbmReport.Table>(), new HashSet<string>(), latest).State.Should().Be(QbmReportRules.Current);
    }

    [Fact]
    public void The_workbook_lists_computed_value_findings()
    {
        var table = new QbmReport.Table(1, 10, "q1", "Sessions", 101, 1, "validated", 10, 1, 10, 10, 1, 10, Second, 10, 0, 0, 0);
        var report = new QbmReport
        {
            AppName = "App", QbRealm = "r", QbAppId = "a", PbAppId = 9, TenantId = 17, GeneratedOn = Second, Tables = [table],
            Gate6Issues = [Issue(3, QbComputedCheck.Summary, Second), Issue(4, QbComputedCheck.FormulaBroken, Second, fid: 48)],
        };
        using var stream = new MemoryStream();
        QbmReportWriter.Write(report, stream);
        stream.Position = 0;
        using var wb = new XLWorkbook(stream);

        var sheet = wb.Worksheet("Computed Values");
        sheet.Cell(2, 4).GetDouble().Should().Be(48);
        sheet.Cell(2, 5).GetString().Should().Be("Gap");
        sheet.Cell(2, 6).GetString().Should().Be(QbComputedCheck.FormulaBroken);
        wb.Worksheet("Tables").Cell(2, 32).GetString().Should().Be("Differ (1)");
        var summary = wb.Worksheet("Summary").RangeUsed()!.Rows().Where(r => !r.Cell(2).IsEmpty()).GroupBy(r => r.Cell(1).GetString()).Select(g => g.First())
            .ToDictionary(r => r.Cell(1).GetString(), r => r.Cell(2).GetString());
        summary["Gate 6 – computed values (sample, informational)"].Should().Be("0 of 1");
    }
}
