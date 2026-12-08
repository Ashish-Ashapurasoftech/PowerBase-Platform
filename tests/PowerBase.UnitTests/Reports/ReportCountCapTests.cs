using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records;
using PowerBase.Application.Records.Queries.ListRecords;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Repositories;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// <c>Reports:CountCap</c> (T-02.7): a page's total can be capped so it never reads more than cap + 1 rows. The default is unset: exactly
/// today's behaviour (no cap reaches the repository, the total is exact, <c>totalCountIsCapped</c> is false).
/// </summary>
public class ReportCountCapTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IReportRepository _reportRepo = Substitute.For<IReportRepository>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IUserRepository _userRepo = Substitute.For<IUserRepository>();
    private readonly IAppUserRepository _appUserRepo = Substitute.For<IAppUserRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IFormulaProjector _formulaProjector = Substitute.For<IFormulaProjector>();
    private readonly PowerBase.Application.Relationships.IRelationalProjector _relationalProjector = Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>();

    private readonly AppTable _table = new() { Id = 5, PublicId = Guid.NewGuid(), Name = "T", PhysicalTableName = PhysicalNaming.TableName(5) };
    private readonly Report _report;

    public ReportCountCapTests()
    {
        _queryContext.TenantId.Returns(1L);
        _queryContext.UserId.Returns(1L);
        var field = new AppField { Id = 1, Fid = 1, Name = "Field1", TypeCode = "Text", IsReportable = true };
        _tableRepo.GetByPublicIdAsync(_table.PublicId).Returns(_table);
        _tableRepo.GetByIdAsync(_table.Id).Returns(_table);
        _fieldRepo.ListByTableAsync(_table.Id).Returns(new List<AppField> { field });
        _enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(new TableAccessContext { Unrestricted = true, VisibleFields = ci.Arg<IReadOnlyList<AppField>>() }));
        _recordRepo.ListAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<FilterGroup?>(),
                Arg.Any<IReadOnlyList<SortSpec>?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
        _relationalProjector.ProjectAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => (IReadOnlyList<IReadOnlyDictionary<long, object?>>)ci.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>()
                .Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());
        _formulaProjector.Project(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>?>(), Arg.Any<AppTable?>())
            .Returns(ci => ci.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>()
                .Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());

        _report = new Report
        {
            Id = 10, PublicId = Guid.NewGuid(), AppTableId = _table.Id, Name = "R", ReportType = "Table", Visibility = "Personal",
            Definition = JsonSerializer.Serialize(new ReportDefinition { Columns = [1L] }), CreatedOn = DateTime.UtcNow,
        };
        _reportRepo.GetVisibleReportAsync(Arg.Any<Guid>()).Returns(_report);
        _appUserRepo.GetUserAppPermissionsAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string> { PermissionCodes.ReportsRead });
    }

    private static IOptions<ReportCountOptions>? Options(int? cap) => cap is null ? null : Microsoft.Extensions.Options.Options.Create(new ReportCountOptions { CountCap = cap.Value });

    private int? _seenCap;
    private int _countCalls;

    private void CountReturns(int count) =>
        _recordRepo.CountAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlySet<long>?>(), Arg.Any<int?>())
            .Returns(ci =>
            {
                _seenCap = ci.ArgAt<int?>(6);
                _countCalls++;
                return count;
            });

    private ListRecordsQueryHandler ListHandler(int? cap) =>
        new(_tableRepo, _fieldRepo, _recordRepo, _enforcer, _userRepo, _formulaProjector, _relationalProjector, countOptions: Options(cap));

    private RunReportQueryHandler ReportHandler(int? cap) =>
        new(_reportRepo, _tableRepo, _fieldRepo, _recordRepo, _enforcer, _userRepo, _formulaProjector, _relationalProjector,
            Substitute.For<IAzureSearchService>(), _appUserRepo, _queryContext, Substitute.For<ILogger<RunReportQueryHandler>>(), countOptions: Options(cap));

    private int? CapSentToTheRepository()
    {
        _countCalls.Should().Be(1, "one count per page");
        return _seenCap;
    }

    // ── the option and the helper ─────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    public void Unset_zero_or_negative_means_no_cap(int? configured)
    {
        CountCap.From(configured is null ? (ReportCountOptions?)null : new ReportCountOptions { CountCap = configured.Value }).Should().BeNull();
        CountCap.From(Options(configured)).Should().BeNull();
        new ReportCountOptions().CountCap.Should().Be(0, "the default is the exact count");
    }

    [Fact]
    public void A_positive_value_is_the_cap() => CountCap.From(Options(50_000)).Should().Be(50_000);

    [Theory]
    [InlineData(10, 100, 10, false)]      // under the cap: exact
    [InlineData(100, 100, 100, false)]    // exactly the cap: exact, not "more"
    [InlineData(101, 100, 100, true)]     // the one extra row the query reads: "more than the cap"
    [InlineData(-1, 100, -1, false)]      // a skipped count stays skipped
    [InlineData(7, null, 7, false)]       // no cap: untouched
    [InlineData(int.MaxValue, null, int.MaxValue, false)]
    public void Apply_turns_what_was_counted_into_a_total_and_a_flag(int counted, int? cap, int expectedTotal, bool expectedCapped) =>
        CountCap.Apply(counted, cap).Should().Be((expectedTotal, expectedCapped));

    // ── the SQL ───────────────────────────────────────────────────────────────

    [Fact]
    public void Without_a_cap_the_count_sql_is_exactly_what_it_was()
    {
        RecordRepository.BuildCountSql("data.t_5", "", "", capped: false).Should().Be("SELECT COUNT(*) FROM data.t_5 WHERE IsDeleted = 0");
        RecordRepository.BuildCountSql("data.t_5", " t", " AND (f_6 = @fv0)", capped: false)
            .Should().Be("SELECT COUNT(*) FROM data.t_5 t WHERE IsDeleted = 0 AND (f_6 = @fv0)");
    }

    [Fact]
    public void With_a_cap_the_count_reads_at_most_cap_plus_one_rows_through_a_derived_table()
    {
        RecordRepository.BuildCountSql("data.t_5", "", " AND (f_6 = @fv0)", capped: true)
            .Should().Be("SELECT COUNT(*) FROM (SELECT TOP (@cap + 1) 1 AS x FROM data.t_5 WHERE IsDeleted = 0 AND (f_6 = @fv0)) counted");
        RecordRepository.BuildCountSql("data.t_5", " t", "", capped: true)
            .Should().Contain("FROM data.t_5 t WHERE IsDeleted = 0").And.Contain("TOP (@cap + 1)");
    }

    // ── the record list ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task The_record_list_total_is_exact_and_no_cap_reaches_the_repository_by_default(int? configured)
    {
        CountReturns(1_234_567);

        var result = await ListHandler(configured).HandleAsync(new ListRecordsQuery(_table.PublicId, 1, 20));

        result.TotalCount.Should().Be(1_234_567);
        result.TotalCountIsCapped.Should().BeFalse();
        CapSentToTheRepository().Should().BeNull();
    }

    [Fact]
    public async Task With_a_cap_a_record_list_over_it_says_at_least_the_cap()
    {
        CountReturns(1_001);      // the repository read cap + 1 rows

        var result = await ListHandler(1_000).HandleAsync(new ListRecordsQuery(_table.PublicId, 1, 20));

        result.TotalCount.Should().Be(1_000);
        result.TotalCountIsCapped.Should().BeTrue();
        CapSentToTheRepository().Should().Be(1_000);
    }

    [Theory]
    [InlineData(999)]
    [InlineData(1_000)]
    public async Task With_a_cap_a_record_list_within_it_is_still_exact(int matches)
    {
        CountReturns(matches);

        var result = await ListHandler(1_000).HandleAsync(new ListRecordsQuery(_table.PublicId, 1, 20));

        result.TotalCount.Should().Be(matches);
        result.TotalCountIsCapped.Should().BeFalse();
    }

    // ── a Table report ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task A_table_report_total_is_exact_and_no_cap_reaches_the_repository_by_default(int? configured)
    {
        CountReturns(9_876_543);

        var result = await ReportHandler(configured).HandleAsync(new RunReportQuery(_report.PublicId, 1, 20));

        result.TotalCount.Should().Be(9_876_543);
        result.TotalCountIsCapped.Should().BeFalse();
        CapSentToTheRepository().Should().BeNull();
    }

    [Fact]
    public async Task With_a_cap_a_table_report_over_it_says_at_least_the_cap()
    {
        CountReturns(50_001);

        var result = await ReportHandler(50_000).HandleAsync(new RunReportQuery(_report.PublicId, 1, 20));

        result.TotalCount.Should().Be(50_000);
        result.TotalCountIsCapped.Should().BeTrue();
        CapSentToTheRepository().Should().Be(50_000);
    }

    [Fact]
    public async Task With_a_cap_a_table_report_within_it_is_exact()
    {
        CountReturns(321);

        var result = await ReportHandler(50_000).HandleAsync(new RunReportQuery(_report.PublicId, 1, 20));

        result.TotalCount.Should().Be(321);
        result.TotalCountIsCapped.Should().BeFalse();
    }
}
