using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Formula;
using PowerBase.Formula.Querying;

namespace PowerBase.UnitTests.Formulas;

/// <summary>
/// The 500-query budget and the 1,000-row cap of the cross-table formula functions are limits, not answers. Past them a call returns
/// what it always did (so no value changes), but the truncation is now recorded and logged once, instead of being silent (PB-02 / C-01).
/// </summary>
public class CrossTableQueryContextLimitsTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly CapturingLogger _logger = new();
    private readonly Guid _tableGuid = Guid.NewGuid();
    private readonly AppTable _table;

    public CrossTableQueryContextLimitsTests()
    {
        _table = new AppTable { Id = 9, PublicId = _tableGuid, Name = "Items", AppId = 1 };
        _tableRepo.GetByPublicIdAsync(_tableGuid, Arg.Any<CancellationToken>()).Returns(_table);
        _fieldRepo.ListByTableAsync(9, Arg.Any<CancellationToken>())
            .Returns(new List<AppField> { new() { Id = 7, Fid = 7, Name = "Qty", TypeCode = "Number" } });
        _recordRepo.ExistsAsync(Arg.Any<AppTable>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(true);
    }

    private CrossTableQueryContext Context(int budget = CrossTableQueryContext.DefaultQueryBudget) =>
        new(_tableRepo, _fieldRepo, _recordRepo, currentTable: null, queryBudget: budget, logger: _logger);

    private static RecordQuery Query() => RecordQueryParser.TryParse("{7.GT.0}", out var q) ? q : throw new InvalidOperationException();

    private static List<IReadOnlyDictionary<string, object?>> Rows(int count) =>
        Enumerable.Range(1, count).Select(i => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = (long)i }).ToList();

    private void ListReturns(int count) =>
        _recordRepo.ListAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), 1, Arg.Any<int>(), Arg.Any<FilterGroup?>(),
                Arg.Any<IReadOnlyList<SortSpec>?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(Rows(count));

    // ── the query budget ──────────────────────────────────────────────────────

    [Fact]
    public void Within_the_budget_nothing_is_flagged_and_nothing_is_logged()
    {
        var ctx = Context(budget: 3);

        for (var i = 0; i < 3; i++) ctx.RecordExists(_tableGuid.ToString(), i).Should().BeTrue();

        ctx.BudgetExhausted.Should().BeFalse();
        ctx.BudgetRefusals.Should().Be(0);
        ctx.Incomplete.Should().BeFalse();
        _logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void The_first_call_past_the_budget_is_refused_as_ever_and_now_recorded()
    {
        var ctx = Context(budget: 2);
        var id = _tableGuid.ToString();

        ctx.RecordExists(id, 1).Should().BeTrue();
        ctx.RecordExists(id, 2).Should().BeTrue();
        ctx.BudgetExhausted.Should().BeFalse("the budget is spent but nothing was refused yet");

        ctx.RecordExists(id, 3).Should().BeFalse("the same answer as before: a refused call is false / null / empty");
        ctx.FindRecordByField(id, 7, "x").Should().BeNull();
        ctx.QueryRecords(id, Query()).Should().BeEmpty();
        ctx.GetFieldValues(id, [1L], 7).Should().BeEmpty();

        ctx.BudgetExhausted.Should().BeTrue();
        ctx.BudgetRefusals.Should().Be(4);
        ctx.Incomplete.Should().BeTrue();
        _recordRepo.Received(2).ExistsAsync(Arg.Any<AppTable>(), Arg.Any<long>(), Arg.Any<CancellationToken>());   // refused calls read nothing
    }

    [Fact]
    public void One_warning_is_logged_per_context_however_many_calls_are_refused()
    {
        var ctx = Context(budget: 1);
        var id = _tableGuid.ToString();

        for (var i = 0; i < 25; i++) ctx.RecordExists(id, i);

        ctx.BudgetRefusals.Should().Be(24);
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("budget").And.Contain("RecordExists");
    }

    [Fact]
    public void A_name_lookup_past_the_budget_is_refused_and_recorded_too()
    {
        var ctx = new CrossTableQueryContext(_tableRepo, _fieldRepo, _recordRepo, _table, queryBudget: 0, logger: _logger);

        ctx.ResolveTableId("Orders").Should().BeEmpty();

        ctx.BudgetExhausted.Should().BeTrue();
    }

    [Fact]
    public void A_context_without_a_logger_still_records()
    {
        var ctx = new CrossTableQueryContext(_tableRepo, _fieldRepo, _recordRepo, currentTable: null, queryBudget: 0);

        ctx.RecordExists(_tableGuid.ToString(), 1).Should().BeFalse();

        ctx.BudgetExhausted.Should().BeTrue();
    }

    // ── the 1,000-row cap ─────────────────────────────────────────────────────

    [Fact]
    public void A_query_matching_more_than_the_cap_returns_the_first_thousand_as_ever_and_is_flagged()
    {
        ListReturns(CrossTableQueryContext.MaxRowsPerQuery + 1);
        var ctx = Context();

        var ids = ctx.QueryRecords(_tableGuid.ToString(), Query());

        ids.Should().HaveCount(CrossTableQueryContext.MaxRowsPerQuery).And.StartWith([1L, 2L, 3L]);
        ids[^1].Should().Be(CrossTableQueryContext.MaxRowsPerQuery);
        ctx.RowCapHit.Should().BeTrue();
        ctx.RowCapHits.Should().Be(1);
        ctx.BudgetExhausted.Should().BeFalse();
        ctx.Incomplete.Should().BeTrue();
    }

    [Fact]
    public void A_query_matching_exactly_the_cap_is_not_a_truncation()
    {
        ListReturns(CrossTableQueryContext.MaxRowsPerQuery);
        var ctx = Context();

        ctx.QueryRecords(_tableGuid.ToString(), Query()).Should().HaveCount(CrossTableQueryContext.MaxRowsPerQuery);

        ctx.RowCapHit.Should().BeFalse();
        ctx.Incomplete.Should().BeFalse();
        _logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void The_query_asks_for_one_row_more_than_the_cap_only_to_tell_cut_from_complete()
    {
        ListReturns(3);

        Context().QueryRecords(_tableGuid.ToString(), Query()).Should().Equal(1L, 2L, 3L);

        _recordRepo.Received(1).ListAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), 1, CrossTableQueryContext.MaxRowsPerQuery + 1,
            Arg.Any<FilterGroup?>(), Arg.Any<IReadOnlyList<SortSpec>?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void One_warning_is_logged_per_context_however_many_queries_are_cut()
    {
        ListReturns(CrossTableQueryContext.MaxRowsPerQuery + 5);
        var ctx = Context();

        for (var i = 0; i < 10; i++) ctx.QueryRecords(_tableGuid.ToString(), Query());

        ctx.RowCapHits.Should().Be(10);
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("cut");
    }

    // ── what the projector exposes ────────────────────────────────────────────

    private FormulaProjector Projector()
    {
        var qc = Substitute.For<IQueryContext>();
        qc.UserId.Returns(0L);
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        return new FormulaProjector(new FormulaEngine(), qc, runtime, _tableRepo, _fieldRepo, _recordRepo, Substitute.For<IAppRepository>(),
            logger: new CapturingLogger<FormulaProjector>(_logger));
    }

    private static AppField SumFormula() => new()
    {
        Id = 30, Fid = 30, Name = "C_30", Label = "Total", TypeCode = "Formula_Number", AppTableId = 9,
        Settings = JsonSerializer.Serialize(new { expression = "SumValues(GetRecords(\"{7.GT.0}\"), 7)" }),
    };

    private static List<IReadOnlyDictionary<string, object?>> EmptyRows(int count) =>
        Enumerable.Range(0, count).Select(_ => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>()).ToList();

    [Fact]
    public void The_projector_reports_nothing_when_no_limit_was_reached()
    {
        ListReturns(2);
        var projector = Projector();

        projector.Project([SumFormula()], EmptyRows(3), null, _table);

        projector.CrossTableIncomplete.Should().BeFalse();
        projector.CrossTableBudgetExhausted.Should().BeFalse();
        projector.CrossTableRowCapHit.Should().BeFalse();
        _logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void The_projector_reports_a_row_cap_hit_and_the_values_are_unchanged()
    {
        ListReturns(CrossTableQueryContext.MaxRowsPerQuery + 1);
        _recordRepo.GetRowsByIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => ((IReadOnlyCollection<long>)call[2]).ToDictionary(id => id, _ => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["f_7"] = 1m }));
        var projector = Projector();

        var result = projector.Project([SumFormula()], EmptyRows(1), null, _table);

        result[0][30].Should().Be((decimal)CrossTableQueryContext.MaxRowsPerQuery, "the sum is over the first 1,000 records, exactly as before the flag existed");
        projector.CrossTableRowCapHit.Should().BeTrue();
        projector.CrossTableBudgetExhausted.Should().BeFalse();
        projector.CrossTableIncomplete.Should().BeTrue();
    }

    [Fact]
    public void The_501st_row_of_a_batch_is_answered_like_the_first_and_the_question_is_asked_once()
    {
        // One GetRecords call per row, all the same question. The budget used to refuse the 501st row's call (an empty value, silently);
        // a batch now asks each distinct question once, so the budget is not what decides a row's value.
        ListReturns(0);
        var projector = Projector();

        var result = projector.Project([SumFormula()], EmptyRows(CrossTableQueryContext.DefaultQueryBudget + 1), null, _table);

        result.Should().HaveCount(CrossTableQueryContext.DefaultQueryBudget + 1);
        projector.CrossTableBudgetExhausted.Should().BeFalse();
        projector.CrossTableIncomplete.Should().BeFalse();
        _logger.Warnings.Should().BeEmpty();
        _recordRepo.Received(1).ListAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), 1, Arg.Any<int>(), Arg.Any<FilterGroup?>(),
            Arg.Any<IReadOnlyList<SortSpec>?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class CapturingLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
