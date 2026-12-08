using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;
using PowerBase.Formula;
using Xunit;

namespace PowerBase.UnitTests.Records;

/// <summary>
/// A form rule's date conditions are the app's: "today" is the app zone's date, a Date &amp; Time field is an instant that reads as the
/// app zone's wall clock, and "is during" looks at the app zone's day (docs/timezone-per-app-plan.md, Phase 5). A Date field is never moved.
/// </summary>
public class FormRuleServerValidatorTimeZoneTests
{
    private const long StampFid = 6, DayFid = 7;

    private static readonly AppTable Table = new() { Id = 5, AppId = 1 };
    private static readonly List<AppField> Fields =
    [
        new AppField { Id = 106, Fid = (int)StampFid, Name = "Stamp", TypeCode = "DateTime" },
        new AppField { Id = 107, Fid = (int)DayFid, Name = "Day", TypeCode = "Date" },
    ];

    private static readonly TimeZoneInfo Eastern = AppTimeZone.Resolve("America/New_York")!;
    private static readonly TimeZoneInfo Kiritimati = AppTimeZone.Resolve("Pacific/Kiritimati")!;   // UTC+14
    private static readonly TimeZoneInfo PagoPago = AppTimeZone.Resolve("Pacific/Pago_Pago")!;      // UTC-11

    private readonly IFormRuleRepository _rules = Substitute.For<IFormRuleRepository>();
    private readonly IFormRepository _forms = Substitute.For<IFormRepository>();

    private static FormRule PreventSaveWhen(long fieldId, string op, string? value = null, string? valueType = null) => new()
    {
        Id = 1, FormId = 9, Name = "Test rule", IsActive = true, ConditionLogic = "all",
        Conditions = { new FormRuleCondition { ConditionKind = "field", AppFieldId = fieldId, Operator = op, Value = value, ValueType = valueType } },
        Actions = { new FormRuleAction { ActionType = "PreventSave", ActionValue = "Rule fired" } },
    };

    private async Task<bool> FiresAsync(FormRule rule, Dictionary<long, object?> values, TimeZoneInfo? zone)
    {
        _rules.ListActiveByTableIdAsync(Table.Id, Arg.Any<CancellationToken>()).Returns(new[] { rule });
        _forms.GetLayoutAsync(rule.FormId, Arg.Any<CancellationToken>()).Returns(Array.Empty<FormSection>());
        _forms.GetPagesAsync(rule.FormId, Arg.Any<CancellationToken>()).Returns(Array.Empty<FormPage>());

        var violations = await FormRuleServerValidator.CollectViolationsAsync(
            Table, Fields, values, null, currentUserId: 1,
            _rules, _forms,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IUserRepository>(), Substitute.For<IAppUserRepository>(),
            new FormulaEngine(), CancellationToken.None, timeZone: zone);
        return violations.Count > 0;
    }

    [Fact]
    public async Task DateTimeCondition_ReadsTheInstantAsTheAppZoneWallClock()
    {
        // 03:30 UTC on the 16th is 10:30 PM on the 15th in New York.
        var values = new Dictionary<long, object?> { [StampFid] = new DateTime(2026, 11, 16, 3, 30, 0, DateTimeKind.Utc) };
        var rule = PreventSaveWhen(StampFid, "eq", "2026-11-15T22:30");

        (await FiresAsync(rule, values, Eastern)).Should().BeTrue();
        (await FiresAsync(rule, values, TimeZoneInfo.Utc)).Should().BeFalse("in UTC the wall clock is 03:30 on the 16th");
        (await FiresAsync(rule, values, null)).Should().BeFalse("no zone is UTC");
    }

    [Fact]
    public async Task Today_IsTheAppZoneDate()
    {
        var east = AppTimeZone.LocalToday(Kiritimati);
        var values = new Dictionary<long, object?> { [DayFid] = east };
        var rule = PreventSaveWhen(DayFid, "eq", valueType: "today");

        (await FiresAsync(rule, values, Kiritimati)).Should().BeTrue();
        (await FiresAsync(rule, values, PagoPago)).Should().BeFalse("25 hours apart, the two zones are never on the same date");
    }

    [Fact]
    public async Task DuringCurrentDay_OnADateTime_UsesTheAppZoneDay()
    {
        // The instant is the start of today in Kiritimati (UTC+14): still yesterday's date in UTC, today's date in Kiritimati.
        var today = AppTimeZone.LocalToday(Kiritimati);
        var startOfToday = AppTimeZone.StartOfDayUtc(today, Kiritimati);
        var values = new Dictionary<long, object?> { [StampFid] = startOfToday };
        var rule = PreventSaveWhen(StampFid, "during", "1:day", "duringCurrent");

        (await FiresAsync(rule, values, Kiritimati)).Should().BeTrue();
    }

    [Fact]
    public async Task ADateField_IsNeverMoved()
    {
        var values = new Dictionary<long, object?> { [DayFid] = new DateTime(2026, 11, 15) };
        var rule = PreventSaveWhen(DayFid, "eq", "2026-11-15");

        (await FiresAsync(rule, values, Eastern)).Should().BeTrue();
        (await FiresAsync(rule, values, Kiritimati)).Should().BeTrue();
    }
}
