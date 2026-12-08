using FluentAssertions;
using NSubstitute;
using PowerBase.Application.AppLogs;
using PowerBase.Application.Common.Interfaces;
using Xunit;

namespace PowerBase.UnitTests.AppLogs;

/// <summary>
/// The application audit is read by calendar day, and a day is the app zone's day: the zone its times are shown in
/// (docs/timezone-per-app-plan.md, Phase 5/7). An app in UTC reads UTC days, as before.
/// </summary>
public class AppLogDayRangeTimeZoneTests
{
    private static readonly Guid AppPublicId = Guid.NewGuid();

    private static async Task<AppLogFilter> FilterSentAsync(string? zoneId, DateTime? from, DateTime? to)
    {
        var logs = Substitute.For<IAppLogRepository>();
        logs.QueryAsync(Arg.Any<AppLogFilter>(), Arg.Any<CancellationToken>()).Returns((Array.Empty<AppLogEntry>() as IReadOnlyList<AppLogEntry>, 0));
        var apps = Substitute.For<IAppRepository>();
        apps.GetIdByPublicIdAsync(AppPublicId, Arg.Any<CancellationToken>()).Returns(5L);
        apps.GetTimeZoneIdByIdAsync(5, Arg.Any<CancellationToken>()).Returns(zoneId);
        var context = Substitute.For<IQueryContext>();
        context.TenantId.Returns(1L);
        var handler = new AppLogQueryHandler(logs, apps, Substitute.For<IAppTableRepository>(), context);

        await handler.ListAsync(new ListAppLogsQuery(AppPublicId, from, to, null, null, null, null, null));

        return (AppLogFilter)logs.ReceivedCalls().Single().GetArguments()[0]!;
    }

    [Fact]
    public async Task DaysRun_FromTheStartOfTheFirstToTheEndOfTheLast_InTheAppZone()
    {
        // 14-15 Nov 2026 in New York (EST, UTC-5): 14th 00:00 EST = 05:00Z, the end of the 15th = 16th 05:00Z minus a tick.
        var f = await FilterSentAsync("America/New_York", new DateTime(2026, 11, 14), new DateTime(2026, 11, 15));

        f.From.Should().Be(new DateTime(2026, 11, 14, 5, 0, 0));
        f.To.Should().Be(new DateTime(2026, 11, 16, 5, 0, 0).AddTicks(-1));
    }

    [Fact]
    public async Task AnAppInUtc_ReadsUtcDays()
    {
        var f = await FilterSentAsync("UTC", new DateTime(2026, 11, 14), new DateTime(2026, 11, 15));

        f.From.Should().Be(new DateTime(2026, 11, 14));
        f.To.Should().Be(new DateTime(2026, 11, 16).AddTicks(-1));
    }

    [Fact]
    public async Task AnAppWithNoZoneChosen_IsUtc()
    {
        var f = await FilterSentAsync(null, new DateTime(2026, 11, 14), null);

        f.From.Should().Be(new DateTime(2026, 11, 14));
        f.To.Should().BeNull();
    }

    [Fact]
    public async Task ADayWithADaylightSavingJump_IsItsRealLength()
    {
        // Eastern falls back on 1 Nov 2026: that day is 25 hours long, 04:00Z to 05:00Z the next day.
        var f = await FilterSentAsync("America/New_York", new DateTime(2026, 11, 1), new DateTime(2026, 11, 1));

        f.From.Should().Be(new DateTime(2026, 11, 1, 4, 0, 0));
        f.To.Should().Be(new DateTime(2026, 11, 2, 5, 0, 0).AddTicks(-1));
    }
}
