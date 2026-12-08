using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using NSubstitute.Core;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.ExportReport;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// An export must hold the rows the report shows, so the saved filter reaches the record read in the same resolved form a report run gives
/// it: "is the current user" is the user's id, and a relative date ("today") is a real date, or for a Date &amp; Time field the instants
/// that bound that day in the APP's time zone. Before, the export handed the raw saved tree to the SQL builder.
/// </summary>
public class ExportReportFilterResolutionTests
{
    private const long OwnerFid = 40, DayFid = 41, StampFid = 42, NameFid = 6;
    private const long CurrentUserId = 4242;

    private readonly AppTable _table = new() { Id = 17, AppId = 3, PublicId = Guid.NewGuid(), Name = "Orders" };
    private readonly List<AppField> _fields =
    [
        new() { Id = NameFid, Fid = (int)NameFid, Name = "Name", TypeCode = "Text", PhysicalColumnName = "f_6" },
        new() { Id = OwnerFid, Fid = (int)OwnerFid, Name = "Owner", TypeCode = "User", PhysicalColumnName = "f_40" },
        new() { Id = DayFid, Fid = (int)DayFid, Name = "Due", TypeCode = "Date", PhysicalColumnName = "f_41" },
        new() { Id = StampFid, Fid = (int)StampFid, Name = "Starts At", TypeCode = "DateTime", PhysicalColumnName = "f_42" },
    ];

    /// <summary>Runs an export of a Table report with this saved filter in an app on <paramref name="zoneId"/>; returns the filter tree the
    /// record repository was asked to read (a single page, since nothing here is calculated).</summary>
    private async Task<FilterGroup?> ExportAsync(FilterGroup? saved, string zoneId)
    {
        var reportRepo = Substitute.For<IReportRepository>();
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var records = Substitute.For<IRecordRepository>();
        var enforcer = Substitute.For<IRolePermissionEnforcer>();
        var appRepo = Substitute.For<IAppRepository>();
        var queryContext = Substitute.For<IQueryContext>();
        queryContext.UserId.Returns(CurrentUserId);
        appRepo.GetByIdAsync(_table.AppId, Arg.Any<CancellationToken>()).Returns(new App { Id = _table.AppId, TimeZoneId = zoneId });

        var definition = new ReportDefinition { Columns = [NameFid], FilterTree = saved };
        var report = new Report { PublicId = Guid.NewGuid(), AppTableId = _table.Id, Name = "Orders", ReportType = "Table", Definition = JsonSerializer.Serialize(definition) };
        reportRepo.GetByPublicIdAsync(report.PublicId).Returns(report);
        tableRepo.GetByIdAsync(_table.Id).Returns(_table);
        fieldRepo.ListByTableAsync(_table.Id).Returns(_fields);
        enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = false, ViewScope = PowerBase.Domain.Constants.RecordScopes.AllRecords, VisibleFields = _fields });
        records.ListAsync(default!, default!, default, default, default, default, default, default, default).ReturnsForAnyArgs(
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>([]));

        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var projector = new FormulaProjector(new FormulaEngine(), Substitute.For<IQueryContext>(), runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(), Substitute.For<IAppRepository>());
        var handler = new ExportReportQueryHandler(reportRepo, tableRepo, fieldRepo, records, enforcer, Substitute.For<IUserRepository>(), projector,
            Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>(), Substitute.For<IAzureSearchService>(), queryContext,
            appRepo: appRepo);

        await handler.HandleAsync(new ExportReportQuery(report.PublicId, "csv"));

        var read = records.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IRecordRepository.ListAsync)).ToList();
        read.Should().NotBeEmpty("the export reads the matching records");
        return (FilterGroup?)read[0].GetArguments()[4];
    }

    private static FilterGroup Tree(FilterCondition condition) => new() { Logic = "and", Nodes = [new FilterNode { Condition = condition }] };

    private static List<FilterCondition> Leaves(FilterGroup? g) =>
        g!.Nodes.SelectMany(n => n.Condition is { } c ? [c] : Leaves(n.Group)).ToList();

    private static string Instant(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    [Fact]
    public async Task IsCurrentUser_ReachesTheReadAsTheUsersId()
    {
        var tree = await ExportAsync(Tree(new FilterCondition { FieldId = OwnerFid, Operator = "isCurrentUser" }), "UTC");

        var leaf = Leaves(tree).Should().ContainSingle().Subject;
        leaf.Operator.Should().Be("eq");
        leaf.Value.Should().Be(CurrentUserId.ToString());
    }

    [Fact]
    public async Task TodayOnADate_IsTodaysDateInTheAppZone_NotTheServersUtcDate()
    {
        var zone = AppTimeZone.Resolve("Pacific/Kiritimati")!; // UTC+14: its date is ahead of UTC's for 14 hours a day
        var before = AppTimeZone.LocalToday(zone);
        var tree = await ExportAsync(Tree(new FilterCondition { FieldId = DayFid, Operator = "eq", ValueMode = "today" }), "Pacific/Kiritimati");
        var after = AppTimeZone.LocalToday(zone);

        var leaf = Leaves(tree).Should().ContainSingle().Subject;
        leaf.ValueMode.Should().Be("literal");
        leaf.Value.Should().BeOneOf(before.ToString("yyyy-MM-dd"), after.ToString("yyyy-MM-dd"));
    }

    [Fact]
    public async Task TodayOnADateAndTime_IsTheInstantsThatBoundTodayInTheAppZone()
    {
        var zone = AppTimeZone.Resolve("America/New_York")!;
        var before = AppTimeZone.LocalToday(zone);
        var tree = await ExportAsync(Tree(new FilterCondition { FieldId = StampFid, Operator = "eq", ValueMode = "today" }), "America/New_York");
        var after = AppTimeZone.LocalToday(zone);

        var leaves = Leaves(tree);
        leaves.Select(l => l.Operator).Should().Equal("gte", "lt");
        // Midnight to midnight in New York: 04:00 or 05:00 UTC to the same hour a day later (23 or 25 hours on a daylight-saving change).
        leaves[0].Value.Should().BeOneOf(Instant(AppTimeZone.StartOfDayUtc(before, zone)), Instant(AppTimeZone.StartOfDayUtc(after, zone)));
        leaves[1].Value.Should().BeOneOf(Instant(AppTimeZone.StartOfDayUtc(before.AddDays(1), zone)), Instant(AppTimeZone.StartOfDayUtc(after.AddDays(1), zone)));
    }

    [Fact]
    public async Task APlainDayOnADateAndTime_IsTheDayInTheAppZone()
    {
        var tree = await ExportAsync(Tree(new FilterCondition { FieldId = StampFid, Operator = "eq", Value = "2026-11-15" }), "America/New_York");

        Leaves(tree).Select(l => (l.Operator, l.Value)).Should().Equal(("gte", "2026-11-15T05:00:00Z"), ("lt", "2026-11-16T05:00:00Z"));
    }

    [Fact]
    public async Task APlainDayOnADateAndTime_InAUtcApp_IsLeftAlone()
    {
        var tree = await ExportAsync(Tree(new FilterCondition { FieldId = StampFid, Operator = "eq", Value = "2026-11-15" }), "UTC");

        var leaf = Leaves(tree).Should().ContainSingle().Subject;
        (leaf.Operator, leaf.Value).Should().Be(("eq", "2026-11-15"));
    }

    [Fact]
    public async Task ASavedEmptyGroup_IsNoFilterAtAll()
    {
        var tree = await ExportAsync(new FilterGroup { Logic = "and", Nodes = [] }, "UTC");

        tree.Should().BeNull();
    }
}
