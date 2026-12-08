using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Formulas;

/// <summary>
/// A record formula reads and builds timestamps in its app's time zone (docs/timezone-per-app-plan.md, Phase 3): the projector asks the
/// app repository for the zone once per scope and hands it to the formula engine. An app with no zone is UTC, as every app was before.
/// The Eastern values are the ones Quickbase gave on 4 Dec 2026 (12:30Z is 07:30 AM EST).
/// </summary>
public class FormulaProjectorTimeZoneTests
{
    private const long AppId = 7;
    private static readonly AppTable Table = new() { Id = 70, AppId = AppId, PublicId = Guid.NewGuid() };

    private static FormulaProjector NewProjector(string? appZoneId, out IAppRepository appRepo)
    {
        var qc = Substitute.For<IQueryContext>();
        qc.UserId.Returns(0L);
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        appRepo = Substitute.For<IAppRepository>();
        appRepo.GetPublicIdByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        appRepo.GetTimeZoneIdByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(appZoneId);
        return new FormulaProjector(
            new FormulaEngine(), qc, runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(), appRepo);
    }

    private static AppField Field(int fid, string name, string typeCode, string? settings = null) =>
        new() { Id = fid, Fid = fid, Name = name, TypeCode = typeCode, Settings = settings, AppTableId = Table.Id };

    private static AppField Formula(int fid, string name, string resultType, string expression) =>
        Field(fid, name, "Formula", $"{{\"resultType\":\"{resultType}\",\"expression\":{System.Text.Json.JsonSerializer.Serialize(expression)}}}");

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> RowWithStamp(DateTime stampUtc) =>
        [new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = DateTime.SpecifyKind(stampUtc, DateTimeKind.Utc) }];

    private static readonly DateTime Noon = new(2026, 11, 15, 12, 30, 0, DateTimeKind.Utc);

    private static async Task<IReadOnlyDictionary<long, object?>> ProjectAsync(string? appZoneId, DateTime stamp, params AppField[] formulas)
    {
        var fields = new List<AppField> { Field(1, "Stamp", "DateTime") };
        fields.AddRange(formulas);
        var result = await NewProjector(appZoneId, out _).ProjectAsync(fields, RowWithStamp(stamp), table: Table);
        return result[0];
    }

    [Theory]
    [InlineData("America/New_York", 7)]
    [InlineData("Australia/Sydney", 23)]
    [InlineData("UTC", 12)]
    [InlineData(null, 12)]
    public async Task Hour_OfATimestampField_IsTheHourInTheAppZone(string? zoneId, int expectedHour)
    {
        var row = await ProjectAsync(zoneId, Noon, Formula(2, "H", "Number", "Hour([Stamp])"));

        row[2].Should().Be((decimal)expectedHour);
    }

    [Fact]
    public async Task ToDate_OfATimestampField_IsTheAppZoneDay()
    {
        // 23:30 UTC on the 15th is already the 16th in Sydney, still the 15th in New York.
        var late = new DateTime(2026, 11, 15, 23, 30, 0, DateTimeKind.Utc);

        (await ProjectAsync("Australia/Sydney", late, Formula(2, "D", "Date", "ToDate([Stamp])")))[2].Should().Be("2026-11-16");
        (await ProjectAsync("America/New_York", late, Formula(2, "D", "Date", "ToDate([Stamp])")))[2].Should().Be("2026-11-15");
    }

    [Theory]
    [InlineData("America/New_York", "2026-11-15T12:30:00Z")]      // 07:30 AM EST
    [InlineData("Australia/Sydney", "2026-11-14T20:30:00Z")]      // 07:30 AM AEDT (UTC+11)
    [InlineData("UTC", "2026-11-15T07:30:00Z")]
    [InlineData(null, "2026-11-15T07:30:00Z")]
    public async Task ToTimestamp_OfADateAndATime_IsTheInstantInTheAppZone_SentWithAZ(string? zoneId, string expected)
    {
        var row = await ProjectAsync(zoneId, Noon, Formula(2, "T", "DateTime", "ToTimestamp(ToDate(\"2026-11-15\"), ToTimeOfDay(\"07:30 AM\"))"));

        row[2].Should().Be(expected);
    }

    [Fact]
    public async Task TheZoneIsReadOncePerScope_NotPerCall()
    {
        var projector = NewProjector("America/New_York", out var appRepo);
        var fields = new List<AppField> { Field(1, "Stamp", "DateTime"), Formula(2, "H", "Number", "Hour([Stamp])") };

        await projector.ProjectAsync(fields, RowWithStamp(Noon), table: Table);
        await projector.ProjectAsync(fields, RowWithStamp(Noon), table: Table);

        await appRepo.Received(1).GetTimeZoneIdByIdAsync(AppId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnknownZoneSetting_FallsBackToUtc()
    {
        var row = await ProjectAsync("Not/AZone", Noon, Formula(2, "H", "Number", "Hour([Stamp])"));

        row[2].Should().Be(12m);
    }
}
