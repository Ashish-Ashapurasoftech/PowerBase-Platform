using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Diagnostics;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records;
using PowerBase.Application.Records.Queries.ListRecords;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Records;

/// <summary>
/// The interactive cost guard (T-02, PB-01): a request that would stream a big table through the API is, by default, only recorded
/// (Observe: a log line per table and report or user per minute, and the <c>pb.guard.would_refuse</c> counter); in Enforce mode it is refused
/// with a 4xx before the stream starts; Off is today's behaviour exactly. An estimate that cannot be read always allows.
/// </summary>
public class QueryPlanGuardTests
{
    private static long _tenantCounter = 9_000_000;

    private readonly ITableRowEstimator _estimator = Substitute.For<ITableRowEstimator>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly CapturingLogger _logger = new();
    private readonly ManualTime _time = new();
    private readonly AppTable _table = new() { Id = 17, PublicId = Guid.NewGuid(), Name = "Orders" };

    public QueryPlanGuardTests()
    {
        _queryContext.TenantId.Returns(Interlocked.Increment(ref _tenantCounter));   // the log throttle is process-wide: one tenant per test
        _queryContext.UserId.Returns(7L);
        ReportMetrics.RecordGuard("init", refused: false);                           // makes sure the meter exists before a listener starts
    }

    private QueryPlanGuard Guard(QueryGuardMode? mode = null, int? limit = null, ILogger<QueryPlanGuard>? logger = null)
    {
        var options = new QueryGuardOptions();
        if (mode is { } m) options.Mode = m;
        if (limit is { } l) options.MaxInteractiveRows = l;
        return new QueryPlanGuard(Options.Create(options), _estimator, _queryContext, logger ?? _logger, _time);
    }

    private void TableHas(long? rows) => _estimator.EstimateRowsAsync(_table.Id, Arg.Any<CancellationToken>()).Returns(rows);

    // ── the defaults ──────────────────────────────────────────────────────────

    [Fact]
    public void The_defaults_are_Observe_and_fifty_thousand_rows()
    {
        var options = new QueryGuardOptions();

        options.Mode.Should().Be(QueryGuardMode.Observe);
        options.MaxInteractiveRows.Should().Be(50_000);
    }

    [Theory]
    [InlineData("Off", QueryGuardMode.Off)]
    [InlineData("observe", QueryGuardMode.Observe)]
    [InlineData("Enforce", QueryGuardMode.Enforce)]
    public void The_mode_and_the_limit_are_read_from_the_QueryGuard_section(string configured, QueryGuardMode expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["QueryGuard:Mode"] = configured,
            ["QueryGuard:MaxInteractiveRows"] = "1234",
        }).Build();

        var options = config.GetSection(QueryGuardOptions.SectionName).Get<QueryGuardOptions>()!;

        options.Mode.Should().Be(expected);
        options.MaxInteractiveRows.Should().Be(1234);
    }

    [Fact]
    public void An_absent_section_leaves_the_defaults()
    {
        var options = new ConfigurationBuilder().Build().GetSection(QueryGuardOptions.SectionName).Get<QueryGuardOptions>() ?? new QueryGuardOptions();

        options.Mode.Should().Be(QueryGuardMode.Observe);
    }

    // ── Off ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Off_does_nothing_at_all_not_even_asking_for_the_size()
    {
        TableHas(10_000_000);
        using var metrics = new GuardMetrics();

        await Guard(QueryGuardMode.Off).EnsureMayStreamAsync(_table, "t_off");

        await _estimator.DidNotReceiveWithAnyArgs().EstimateRowsAsync(default);
        _logger.Warnings.Should().BeEmpty();
        metrics.Count("t_off").Should().Be(0);
    }

    // ── Observe (the default) ─────────────────────────────────────────────────

    [Fact]
    public async Task Observe_lets_a_big_table_through_counts_it_and_logs_it()
    {
        TableHas(2_000_000);
        using var metrics = new GuardMetrics();

        await Guard().EnsureMayStreamAsync(_table, "t_observe", subject: "report-1");   // does not throw

        metrics.Count("t_observe", "pb.guard.would_refuse").Should().Be(1);
        metrics.Count("t_observe", "pb.guard.refused").Should().Be(0);
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("Observe").And.Contain("t_observe").And.Contain("report-1")
            .And.Contain("Would be refused");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(50_000L)]
    [InlineData(10L)]
    public async Task A_small_table_unknown_size_or_a_failing_estimate_is_allowed_silently(long? rows)
    {
        // 50,000 is the limit itself: "above" means more than.
        TableHas(rows);
        using var metrics = new GuardMetrics();

        await Guard().EnsureMayStreamAsync(_table, "t_small");
        await Guard(QueryGuardMode.Enforce).EnsureMayStreamAsync(_table, "t_small");

        metrics.Count("t_small").Should().Be(0);
        _logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task An_estimate_that_throws_is_unknown_and_so_allowed_in_every_mode()
    {
        _estimator.EstimateRowsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns<long?>(_ => throw new InvalidOperationException("no permission"));

        await Guard().EnsureMayStreamAsync(_table, "t_throws");
        await Guard(QueryGuardMode.Enforce).EnsureMayStreamAsync(_table, "t_throws");
    }

    [Fact]
    public async Task A_cancelled_estimate_is_not_swallowed()
    {
        _estimator.EstimateRowsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns<long?>(_ => throw new OperationCanceledException());

        await Guard().Invoking(g => g.EnsureMayStreamAsync(_table, "t_cancel")).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_limit_is_configurable()
    {
        TableHas(1_500);
        using var metrics = new GuardMetrics();

        await Guard(limit: 2_000).EnsureMayStreamAsync(_table, "t_limit_a");
        await Guard(limit: 1_000).EnsureMayStreamAsync(_table, "t_limit_b");

        metrics.Count("t_limit_a").Should().Be(0);
        metrics.Count("t_limit_b").Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_limit_of_zero_or_less_means_the_default(int configured)
    {
        TableHas(60_000);
        using var metrics = new GuardMetrics();

        await Guard(limit: configured).EnsureMayStreamAsync(_table, "t_default_limit");

        metrics.Count("t_default_limit").Should().Be(1, "60,000 is above the default 50,000");
    }

    // ── the log throttle ──────────────────────────────────────────────────────

    [Fact]
    public async Task The_log_is_one_line_per_table_and_subject_per_minute_but_every_request_is_counted()
    {
        TableHas(2_000_000);
        using var metrics = new GuardMetrics();
        var guard = Guard();

        for (var i = 0; i < 5; i++) await guard.EnsureMayStreamAsync(_table, "t_throttle", subject: "report-1");
        _logger.Warnings.Should().HaveCount(1);
        metrics.Count("t_throttle").Should().Be(5);

        await guard.EnsureMayStreamAsync(_table, "t_throttle", subject: "report-2");
        _logger.Warnings.Should().HaveCount(2, "another report is another line");

        _time.Advance(TimeSpan.FromSeconds(59));
        await guard.EnsureMayStreamAsync(_table, "t_throttle", subject: "report-1");
        _logger.Warnings.Should().HaveCount(2, "still inside the minute");

        _time.Advance(TimeSpan.FromSeconds(2));
        await guard.EnsureMayStreamAsync(_table, "t_throttle", subject: "report-1");
        _logger.Warnings.Should().HaveCount(3, "a minute later it is logged again");
    }

    [Fact]
    public async Task Without_a_subject_the_user_is_what_the_line_is_per()
    {
        TableHas(2_000_000);
        var guard = Guard();

        await guard.EnsureMayStreamAsync(_table, "t_user");
        await guard.EnsureMayStreamAsync(_table, "t_user");

        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("for 7 ");
    }

    // ── Enforce ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Enforce_refuses_a_big_table_with_a_4xx_and_a_message_that_says_what_to_do()
    {
        TableHas(2_000_000);
        using var metrics = new GuardMetrics();

        var act = () => Guard(QueryGuardMode.Enforce).EnsureMayStreamAsync(_table, "t_enforce");

        var ex = (await act.Should().ThrowAsync<BadRequestException>()).Which;       // the API maps BadRequestException to HTTP 400
        ex.ErrorCode.Should().Be(QueryPlanGuard.ErrorCode);
        ex.Message.Should().Contain("stored or indexed").And.Contain("background").And.Contain("2,000,000").And.Contain("50,000");
        metrics.Count("t_enforce", "pb.guard.refused").Should().Be(1);
        metrics.Count("t_enforce", "pb.guard.would_refuse").Should().Be(0);
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("Enforce").And.Contain("Refused");
    }

    [Fact]
    public async Task Enforce_allows_a_table_at_or_under_the_limit()
    {
        TableHas(50_000);

        await Guard(QueryGuardMode.Enforce).EnsureMayStreamAsync(_table, "t_enforce_ok");
    }

    // ── where the handlers consult it ─────────────────────────────────────────

    private static readonly AppField Amount = new() { Id = 6, Fid = 6, Name = "Amount", TypeCode = "Currency" };
    private static readonly AppField Label = new() { Id = 7, Fid = 7, Name = "Label", TypeCode = "Formula_Text", Settings = """{"expression":"[Amount] & \"x\""}""" };

    private (ListRecordsQueryHandler Handler, IRecordRepository Records) ListHandler(IQueryPlanGuard? guard)
    {
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var records = Substitute.For<IRecordRepository>();
        var enforcer = Substitute.For<IRolePermissionEnforcer>();
        var formulas = Substitute.For<IFormulaProjector>();
        var relational = Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>();
        tableRepo.GetByPublicIdAsync(_table.PublicId).Returns(_table);
        fieldRepo.ListByTableAsync(_table.Id).Returns(new List<AppField> { Amount, Label });
        // A role rule on a calculated field with no stored column: the list streams every row of the table in memory.
        enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext
            {
                Unrestricted = false, ViewScope = PowerBase.Domain.Constants.RecordScopes.AllRecords, VisibleFields = [Amount],
                ViewFilter = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 7, Operator = "contains", Value = "1" } }] },
            });
        records.ListBatchAfterIdAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<long>(), Arg.Any<int>(),
                Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
        return (new ListRecordsQueryHandler(tableRepo, fieldRepo, records, enforcer, Substitute.For<IUserRepository>(), formulas, relational, queryGuard: guard), records);
    }

    [Fact]
    public async Task The_record_list_consults_the_guard_before_it_streams_the_table()
    {
        var guard = Substitute.For<IQueryPlanGuard>();
        var (handler, _) = ListHandler(guard);

        await handler.HandleAsync(new ListRecordsQuery(_table.PublicId, 1, 20));

        await guard.Received(1).EnsureMayStreamAsync(_table, QueryGuardEntry.ListRecords, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enforce_stops_the_record_list_before_any_row_is_read()
    {
        TableHas(5_000_000);
        var (handler, records) = ListHandler(Guard(QueryGuardMode.Enforce));

        await handler.Invoking(h => h.HandleAsync(new ListRecordsQuery(_table.PublicId, 1, 20))).Should().ThrowAsync<BadRequestException>();

        await records.DidNotReceiveWithAnyArgs().ListBatchAfterIdAsync(default!, default!, default, default, default, default, default, default);
    }

    [Fact]
    public async Task Observe_lets_the_record_list_stream_as_before()
    {
        TableHas(5_000_000);
        var (handler, records) = ListHandler(Guard());

        var result = await handler.HandleAsync(new ListRecordsQuery(_table.PublicId, 1, 20));

        result.TotalCount.Should().Be(0);
        await records.ReceivedWithAnyArgs().ListBatchAfterIdAsync(default!, default!, default, default, default, default, default, default);
        _logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task A_record_list_with_no_guard_is_exactly_as_before()
    {
        var (handler, records) = ListHandler(null);

        await handler.HandleAsync(new ListRecordsQuery(_table.PublicId, 1, 20));

        await records.ReceivedWithAnyArgs().ListBatchAfterIdAsync(default!, default!, default, default, default, default, default, default);
    }

    [Fact]
    public async Task The_view_rule_scope_consults_the_guard_before_it_streams()
    {
        var guard = Substitute.For<IQueryPlanGuard>();
        var records = Substitute.For<IRecordRepository>();
        records.ListBatchAfterIdAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<long>(), Arg.Any<int>(),
                Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
        var access = new TableAccessContext
        {
            Unrestricted = false, ViewScope = PowerBase.Domain.Constants.RecordScopes.AllRecords, VisibleFields = [Amount],
            ViewFilter = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 7, Operator = "contains", Value = "1" } }] },
        };

        await ViewableRowIds.ResolveScopeAsync(access, _table, [Amount, Label], records,
            Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>(), Substitute.For<IFormulaProjector>(), guard: guard);

        await guard.Received(1).EnsureMayStreamAsync(_table, QueryGuardEntry.ViewableRows, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_view_rule_that_runs_in_sql_never_reaches_the_guard()
    {
        var guard = Substitute.For<IQueryPlanGuard>();
        var access = new TableAccessContext
        {
            Unrestricted = false, ViewScope = PowerBase.Domain.Constants.RecordScopes.AllRecords, VisibleFields = [Amount],
            ViewFilter = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 6, Operator = "gt", Value = "1" } }] },
        };

        var scope = await ViewableRowIds.ResolveScopeAsync(access, _table, [Amount, Label], Substitute.For<IRecordRepository>(),
            Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>(), Substitute.For<IFormulaProjector>(), guard: guard);

        scope.Kind.Should().Be(ViewRowScopeKind.Sql);
        await guard.DidNotReceiveWithAnyArgs().EnsureMayStreamAsync(default!, default!, default, default);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class CapturingLogger : ILogger<QueryPlanGuard>
    {
        public ConcurrentQueue<string> WarningQueue { get; } = new();
        public IReadOnlyList<string> Warnings => WarningQueue.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) WarningQueue.Enqueue(formatter(state, exception));
        }
    }

    /// <summary>Collects the guard's counters; every test uses its own <c>entry</c> tag, so tests running side by side do not mix.</summary>
    private sealed class GuardMetrics : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentBag<(string Instrument, string? Entry, long Value)> _measurements = [];

        public GuardMetrics()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ReportMetrics.MeterName && instrument.Name.StartsWith("pb.guard.", StringComparison.Ordinal))
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                string? entry = null;
                foreach (var tag in tags) if (tag.Key == "entry") entry = tag.Value as string;
                _measurements.Add((instrument.Name, entry, value));
            });
            _listener.Start();
        }

        public long Count(string entry, string? instrument = null) =>
            _measurements.Where(m => m.Entry == entry && (instrument is null || m.Instrument == instrument)).Sum(m => m.Value);

        public void Dispose() => _listener.Dispose();
    }
}
