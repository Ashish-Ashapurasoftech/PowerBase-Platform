using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.API.Controllers;
using PowerBase.API.Services;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// Next-page prefetch of Table reports (<c>ResultCache:Prefetch</c>): which pages are read ahead, that the page that is stored has exactly the
/// question (= cache key) the browser asks for it with, and the limits. The handler is the real one on substituted repositories.
/// </summary>
[Collection("ReportPagePrefetcher")]   // the in-flight list, the report kinds and the job counters are process-wide
public class ReportPagePrefetchTests
{
    private const long AppId = 7;
    private const int PageSize = 5;

    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IReportRepository _reportRepo = Substitute.For<IReportRepository>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IReportResultCache _cache = Substitute.For<IReportResultCache>();
    private readonly PowerBase.Application.Relationships.IRelationalProjector _relationalProjector = Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>();

    private readonly AppTable _table = new() { Id = 5, AppId = AppId, PublicId = Guid.NewGuid(), Name = "T", PhysicalTableName = PhysicalNaming.TableName(5) };
    private readonly Report _report;
    private readonly IServiceScopeFactory _scopes;

    private readonly object _gate = new();
    private readonly List<string> _lookedUp = [];
    private readonly List<(string Key, byte[] Body)> _stored = [];
    private readonly List<int> _pagesRead = [];
    private readonly Dictionary<string, byte[]> _alreadyCached = [];
    private readonly Dictionary<int, int> _rowsOnPage = [];
    private TaskCompletionSource? _listGate;
    private TaskCompletionSource? _lookupGate;

    public ReportPagePrefetchTests()
    {
        ReportPagePrefetcher.ResetForTests();
        _queryContext.TenantId.Returns(1L);
        _queryContext.UserId.Returns(1L);
        _queryContext.TenantRole.Returns("User");
        _queryContext.UserName.Returns("u");
        _queryContext.UserEmail.Returns("u@example.com");
        _queryContext.Permissions.Returns((IReadOnlySet<string>)new HashSet<string>());
        _cache.MaxBodyBytes.Returns(1_000_000);

        _report = new Report
        {
            Id = 10, PublicId = Guid.NewGuid(), AppTableId = _table.Id, Name = "R", ReportType = "Table", Visibility = "Personal",
            Definition = JsonSerializer.Serialize(new ReportDefinition { Columns = [1L] }), CreatedOn = DateTime.UtcNow,
        };

        // The cache: key = the question, so a test can tell which page a key was for; a body only for what a test put in _alreadyCached.
        _cache.LookupAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(async ci =>
        {
            var question = ci.ArgAt<string>(1);
            lock (_gate) _lookedUp.Add(question);
            if (_lookupGate is { } gate) await gate.Task;
            byte[]? body;
            lock (_gate) _alreadyCached.TryGetValue(question, out body);
            return new ReportResultLookup("k:" + question, body);
        });
        _cache.When(c => c.Store(Arg.Any<ReportResultLookup>(), Arg.Any<byte[]>()))
            .Do(ci => { lock (_gate) _stored.Add((ci.Arg<ReportResultLookup>().Key!, ci.Arg<byte[]>())); });

        var field = new AppField { Id = 1, Fid = 1, Name = "Name", TypeCode = "Text", IsReportable = true };
        _reportRepo.GetVisibleReportAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_report);
        _tableRepo.GetByIdAsync(_table.Id, Arg.Any<CancellationToken>()).Returns(_table);
        _appRepo.GetByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(new App { IsEncrypted = false });
        _fieldRepo.ListByTableAsync(_table.Id, Arg.Any<CancellationToken>()).Returns(new List<AppField> { field });
        _recordRepo.ListAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<FilterGroup?>(),
                Arg.Any<IReadOnlyList<SortSpec>?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>())
            .Returns(async ci =>
            {
                var page = ci.ArgAt<int>(2);
                lock (_gate) _pagesRead.Add(page);
                if (_listGate is { } gate) await gate.Task;
                var rows = _rowsOnPage.TryGetValue(page, out var n) ? n : PageSize;
                return (IReadOnlyList<IReadOnlyDictionary<string, object?>>)Enumerable.Range(0, rows)
                    .Select(i => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                    {
                        ["PublicId"] = Guid.NewGuid(), ["CreatedOn"] = DateTime.UtcNow, [PhysicalNaming.ColumnName(1)] = $"p{page}-{i}",
                    }).ToList();
            });
        _recordRepo.CountAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlySet<long>?>(), Arg.Any<int?>()).Returns(12);
        _enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(new TableAccessContext
            {
                Unrestricted = true,
                VisibleFields = ci.Arg<IReadOnlyList<AppField>>(),
                EditableFieldIds = ci.Arg<IReadOnlyList<AppField>>().Where(f => !f.IsSystem).Select(f => f.Id).ToHashSet(),
            }));
        _relationalProjector.ProjectAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => (IReadOnlyList<IReadOnlyDictionary<long, object?>>)ci.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>()
                .Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());

        var handler = new RunReportQueryHandler(_reportRepo, _tableRepo, _fieldRepo, _recordRepo, _enforcer, Substitute.For<IUserRepository>(),
            Substitute.For<PowerBase.Application.Formulas.IFormulaProjector>(), _relationalProjector, Substitute.For<IAzureSearchService>(),
            Substitute.For<IAppUserRepository>(), _queryContext, Substitute.For<ILogger<RunReportQueryHandler>>(), appRepo: _appRepo);

        var services = new ServiceCollection();
        services.AddSingleton(_queryContext);
        services.AddSingleton(_cache);
        services.AddSingleton(_reportRepo);
        services.AddSingleton(handler);
        services.AddSingleton<IOptions<JsonOptions>>(Options.Create(new JsonOptions()));
        _scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static ReportPrefetchOptions On(int ahead = 1, int maxConcurrent = 4, int perTenant = 2) =>
        new() { Enabled = true, PagesAhead = ahead, MaxConcurrent = maxConcurrent, MaxConcurrentPerTenant = perTenant };

    private ReportPagePrefetcher Prefetcher(ReportPrefetchOptions? options = null) =>
        new(_scopes, _queryContext, _cache, options ?? On(), NullLogger<ReportPagePrefetcher>.Instance);

    private RunReportQuery Page1 => new(_report.PublicId, 1, PageSize);

    /// <summary>What the web app sends for page <paramref name="page"/> of the same list: only the page changes, counts and totals skipped.</summary>
    private RunReportQuery BrowserAsksFor(int page) => new(_report.PublicId, page, PageSize, SkipCount: true, SkipTotals: true);

    private static string KeyOf(RunReportQuery query) => "k:" + ReportsController.ResultQuestion(query);

    private static byte[] AnswerOf(int rows, int totalCount) =>
        Encoding.UTF8.GetBytes($"{{\"data\":{{\"rows\":[{string.Join(",", Enumerable.Repeat("{}", rows))}],\"totalCount\":{totalCount}}}}}");

    private static int PageOf(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("data").GetProperty("page").GetInt32();
    }

    private static async Task Finished(ReportPagePrefetcher sut)
    {
        sut.LastJob.Should().NotBeNull("a read-ahead job was expected to start");
        await sut.LastJob!.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ── Which pages ─────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, 20, 20, 100, false, 1, new[] { 2 })]
    [InlineData(1, 20, 20, 100, false, 3, new[] { 2, 3, 4 })]
    [InlineData(1, 20, 20, 50, false, 5, new[] { 2, 3 })]          // 50 rows = 3 pages: never past the last
    [InlineData(2, 20, 20, 40, false, 2, new int[0])]              // already on the last page
    [InlineData(1, 20, 13, 13, false, 2, new int[0])]              // fewer rows than the page size = the last page
    [InlineData(2, 20, 20, -1, false, 2, new[] { 3, 4 })]          // paging only: no total, only the row rule
    [InlineData(1, 20, 20, 1000, true, 2, new[] { 2, 3 })]         // a capped total is only "at least"
    [InlineData(1, 20, 20, 100, false, 0, new int[0])]             // off
    [InlineData(0, 20, 20, 100, false, 1, new int[0])]
    [InlineData(1, 0, 0, 100, false, 1, new int[0])]
    public void Pages_after_a_page(int page, int pageSize, int rows, int total, bool capped, int ahead, int[] expected) =>
        ReportPrefetchPlan.PagesAfter(page, pageSize, rows, total, capped, ahead).Should().Equal(expected);

    [Fact]
    public void An_answer_is_read_for_its_rows_and_total_whatever_the_case_of_its_names()
    {
        ReportPrefetchPlan.ReadAnswer(AnswerOf(5, 12)).Should().Be((5, 12, false));
        ReportPrefetchPlan.ReadAnswer(Encoding.UTF8.GetBytes("{\"Data\":{\"Rows\":[1,2],\"TotalCount\":-1,\"TotalCountIsCapped\":true}}")).Should().Be((2, -1, true));
        ReportPrefetchPlan.ReadAnswer(Encoding.UTF8.GetBytes("not json")).Should().BeNull();
        ReportPrefetchPlan.ReadAnswer(Encoding.UTF8.GetBytes("{\"data\":{\"columns\":[]}}")).Should().BeNull();
    }

    [Theory]
    [InlineData(false, 3, 0)]   // off wins over a number of pages
    [InlineData(true, 0, 0)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 4, 4)]
    [InlineData(true, 99, 10)]  // never more than the maximum
    [InlineData(true, -2, 0)]
    public void Pages_ahead_follow_the_settings(bool enabled, int pagesAhead, int expected) =>
        new ReportPrefetchOptions { Enabled = enabled, PagesAhead = pagesAhead }.EffectivePagesAhead.Should().Be(expected);

    [Fact]
    public void Prefetch_is_off_by_default() => new ReportPrefetchOptions().EffectivePagesAhead.Should().Be(0);

    // ── Reading ahead ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task After_a_miss_the_next_pages_are_stored_under_the_key_the_browser_asks_with_at_the_users_page_size()
    {
        var sut = Prefetcher(On(ahead: 2));

        sut.QueueAfterRun(Page1, rowsOnPage: PageSize, totalCount: 12, totalIsCapped: false, bodyBytes: 100);
        await Finished(sut);

        _stored.Select(s => s.Key).Should().Equal(KeyOf(BrowserAsksFor(2)), KeyOf(BrowserAsksFor(3)));
        _stored.Select(s => PageOf(s.Body)).Should().Equal(2, 3);
        _pagesRead.Should().Equal(2, 3);
        // The page size of the request that was just answered, not a default: the stored questions say so.
        _lookedUp.Should().OnlyContain(q => q.Contains("\"PageSize\":5"));
        await _recordRepo.DidNotReceiveWithAnyArgs().CountAsync(default!, default!, default, default, default, default, default);
    }

    [Fact]
    public async Task Answering_a_prefetched_page_from_the_cache_keeps_the_next_page_ready()
    {
        var sut = Prefetcher(On(ahead: 1));

        sut.QueueAfterHit(BrowserAsksFor(2), AnswerOf(PageSize, totalCount: -1));
        await Finished(sut);

        _stored.Select(s => s.Key).Should().Equal(KeyOf(BrowserAsksFor(3)));
        _pagesRead.Should().Equal(3);
    }

    [Fact]
    public async Task A_page_that_is_already_cached_is_not_read_again()
    {
        _alreadyCached[ReportsController.ResultQuestion(BrowserAsksFor(2))] = AnswerOf(PageSize, -1);
        var sut = Prefetcher(On(ahead: 2));

        sut.QueueAfterRun(Page1, PageSize, totalCount: 100, totalIsCapped: false, bodyBytes: 100);
        await Finished(sut);

        _pagesRead.Should().Equal(3);
        _stored.Select(s => s.Key).Should().Equal(KeyOf(BrowserAsksFor(3)));
    }

    [Fact]
    public async Task The_last_page_ends_the_job()
    {
        _rowsOnPage[2] = 2;   // fewer rows than the page size: page 2 is the last
        var sut = Prefetcher(On(ahead: 3));

        sut.QueueAfterRun(Page1, PageSize, totalCount: -1, totalIsCapped: false, bodyBytes: 100);
        await Finished(sut);

        _pagesRead.Should().Equal(2);
        _lookedUp.Should().HaveCount(1, "page 3 is never even looked up");
    }

    [Fact]
    public async Task Nothing_is_stored_while_the_cache_cannot_store()
    {
        _cache.LookupAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(ReportResultLookup.None);   // off, down or a write open
        var sut = Prefetcher(On(ahead: 2));

        sut.QueueAfterRun(Page1, PageSize, totalCount: 100, totalIsCapped: false, bodyBytes: 100);
        await Finished(sut);

        _pagesRead.Should().BeEmpty();
        _stored.Should().BeEmpty();
    }

    [Fact]
    public void An_answer_too_big_for_the_cache_is_not_read_ahead()
    {
        var sut = Prefetcher(On());

        sut.QueueAfterRun(Page1, PageSize, totalCount: 100, totalIsCapped: false, bodyBytes: 1_000_001);

        sut.LastJob.Should().BeNull();
    }

    // ── When nothing is read ahead ──────────────────────────────────────────────────────────────

    [Fact]
    public void Off_by_default_nothing_is_read_ahead()
    {
        var sut = Prefetcher(new ReportPrefetchOptions());

        sut.QueueAfterRun(Page1, PageSize, 100, false, 100);
        sut.QueueAfterHit(BrowserAsksFor(2), AnswerOf(PageSize, -1));

        sut.LastJob.Should().BeNull();
        _lookedUp.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paged_summary_prefetch_matches_browser_request_and_stops_at_group_count(bool cacheHit)
    {
        _report.ReportType = "Summary";
        var first = Page1 with { PageSummary = true, SummarySortKey = "name" };
        var next = first with { Page = 2 };
        _alreadyCached[ReportsController.ResultQuestion(next)] = AnswerOf(9, 6);
        var sut = Prefetcher(On(ahead: 3));

        if (cacheHit)
            sut.QueueAfterHit(first, AnswerOf(9, 6));
        else
            sut.QueueAfterRun(first, 9, 6, false, 100);

        await Finished(sut);

        _lookedUp.Should().Equal(ReportsController.ResultQuestion(next));
    }

    [Theory]
    [InlineData("Summary")]
    [InlineData("Chart")]
    public async Task A_cache_hit_on_an_unpaged_report_reads_nothing_ahead(string reportType)
    {
        _report.ReportType = reportType;
        var sut = Prefetcher();

        sut.QueueAfterHit(BrowserAsksFor(2), AnswerOf(PageSize, -1));
        await Finished(sut);

        _lookedUp.Should().BeEmpty();
        _pagesRead.Should().BeEmpty();
    }

    [Fact]
    public void User_tokens_and_PowerFlow_runs_are_not_read_ahead()
    {
        _queryContext.IsUserToken.Returns(true);
        Prefetcher().QueueAfterRun(Page1, PageSize, 100, false, 100);
        _queryContext.IsUserToken.Returns(false);

        _queryContext.IsPipelineExecution.Returns(true);
        var sut = Prefetcher();
        sut.QueueAfterRun(Page1, PageSize, 100, false, 100);

        sut.LastJob.Should().BeNull();
        _lookedUp.Should().BeEmpty();
    }

    // ── Limits and joining ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_request_for_a_page_being_read_ahead_joins_that_read()
    {
        _listGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = Prefetcher();

        sut.QueueAfterRun(Page1, PageSize, 100, false, 100);
        var key = KeyOf(BrowserAsksFor(2));
        for (var i = 0; i < 200 && sut.InFlight(key) is null; i++) await Task.Delay(25);

        var reading = sut.InFlight(key);
        reading.Should().NotBeNull("page 2 is being read");
        sut.InFlight(KeyOf(BrowserAsksFor(3))).Should().BeNull("only that page is being read");
        reading!.IsCompleted.Should().BeFalse();

        _listGate.SetResult();
        var answer = await reading.WaitAsync(TimeSpan.FromSeconds(10));
        await Finished(sut);

        answer.Should().NotBeNull();
        PageOf(answer!).Should().Be(2);
        _stored.Should().ContainSingle(s => s.Key == key).Which.Body.Should().Equal(answer);
    }

    [Fact]
    public async Task Jobs_beyond_the_limit_are_dropped_and_the_slot_is_free_again_afterwards()
    {
        _lookupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Prefetcher(On(maxConcurrent: 1));
        first.QueueAfterRun(Page1, PageSize, 100, false, 100);
        first.LastJob.Should().NotBeNull();

        var second = Prefetcher(On(maxConcurrent: 1));
        second.QueueAfterRun(Page1, PageSize, 100, false, 100);
        second.LastJob.Should().BeNull("the one allowed job is still running");

        _lookupGate.SetResult();
        await Finished(first);

        var third = Prefetcher(On(maxConcurrent: 1));
        third.QueueAfterRun(Page1, PageSize, 100, false, 100);
        third.LastJob.Should().NotBeNull();
        await Finished(third);
    }

    [Fact]
    public async Task One_tenant_cannot_use_every_slot()
    {
        _lookupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Prefetcher(On(perTenant: 1));
        first.QueueAfterRun(Page1, PageSize, 100, false, 100);

        var second = Prefetcher(On(perTenant: 1));
        second.QueueAfterRun(Page1, PageSize, 100, false, 100);

        second.LastJob.Should().BeNull();
        _lookupGate.SetResult();
        await Finished(first);
    }
}
