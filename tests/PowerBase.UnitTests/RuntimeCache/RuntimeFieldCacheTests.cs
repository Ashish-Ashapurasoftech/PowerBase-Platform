using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>P5 of PLAN_Runtime_Field_Cache.md: cached value forms, the SQL stand-in, and the builder.</summary>
public class RuntimeFieldCacheTests
{
    private static AppField Formula(int fid, string type, string expression, long table = 80) => new()
    {
        Id = 5000 + fid, AppTableId = table, Fid = fid, TypeCode = type, Name = $"F{fid}",
        Settings = JsonSerializer.Serialize(new { Expression = expression })
    };

    // ── values ─────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Number", "ValueNum")]
    [InlineData("Boolean", "ValueNum")]
    [InlineData("Date", "ValueDate")]
    [InlineData("DateTime", "ValueDate")]
    [InlineData("Text", "ValueText")]
    [InlineData("MultiSelect", "ValueText")]
    [InlineData("Reference", "ValueNum")]
    [InlineData("Address", null)]
    [InlineData(null, null)]
    public void Column_ByValueType(string? valueType, string? column) => RuntimeCacheValues.Column(valueType).Should().Be(column);

    [Fact]
    public void ToValue_ConvertsToTheColumnsForm()
    {
        RuntimeCacheValues.ToValue(1, true, "ValueNum").Num.Should().Be(1m);
        RuntimeCacheValues.ToValue(1, 12.5, "ValueNum").Num.Should().Be(12.5m);
        RuntimeCacheValues.ToValue(1, new DateTime(2026, 12, 1), "ValueDate").Date.Should().Be(new DateTime(2026, 12, 1));
        RuntimeCacheValues.ToValue(1, new[] { "a", "b" }, "ValueText").Text.Should().Be("a;b");
        RuntimeCacheValues.ToValue(1, new string('x', 500), "ValueText").Text.Should().HaveLength(450);
        RuntimeCacheValues.ToValue(1, "", "ValueText").Text.Should().BeNull();
        RuntimeCacheValues.ToValue(7, null, "ValueNum").Should().Be(new RuntimeCacheValue(7, null, null, null));
    }

    [Fact]
    public void HasValue_IsTrueWhenAnyOfTheThreeColumnsIsFilled_AndZeroFalseAndEmptyTextCount()
    {
        RuntimeCacheValues.HasValue(new RuntimeCacheValue(1, "a", null, null)).Should().BeTrue();
        RuntimeCacheValues.HasValue(new RuntimeCacheValue(1, null, 0m, null)).Should().BeTrue("0 and false are values");
        RuntimeCacheValues.HasValue(new RuntimeCacheValue(1, null, null, new DateTime(2026, 12, 1))).Should().BeTrue();
        RuntimeCacheValues.HasValue(new RuntimeCacheValue(1, null, null, null)).Should().BeFalse();
        // What the projectors give for "nothing" never becomes a stored row: null, an empty text, a number that does not parse, a date that does not parse.
        RuntimeCacheValues.HasValue(RuntimeCacheValues.ToValue(1, null, "ValueNum")).Should().BeFalse();
        RuntimeCacheValues.HasValue(RuntimeCacheValues.ToValue(1, "", "ValueText")).Should().BeFalse();
        RuntimeCacheValues.HasValue(RuntimeCacheValues.ToValue(1, "not a number", "ValueNum")).Should().BeFalse();
        RuntimeCacheValues.HasValue(RuntimeCacheValues.ToValue(1, "not a date", "ValueDate")).Should().BeFalse();
        RuntimeCacheValues.HasValue(RuntimeCacheValues.ToValue(1, false, "ValueNum")).Should().BeTrue();
        RuntimeCacheValues.HasValue(RuntimeCacheValues.ToValue(1, 0, "ValueNum")).Should().BeTrue();
    }

    // ── stand-in ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void StandIn_ReadsTheCacheThroughASubqueryOnTheRowsId()
    {
        var s = RuntimeCacheValues.StandIn(Formula(14, "Formula_Number", "[F1] * 2"), cacheKey: 42)!;

        s.TypeCode.Should().Be("Number");
        s.IsSystem.Should().BeTrue();
        s.Settings.Should().BeNull();
        s.PhysicalColumnName.Should().Be(
            "(SELECT rfv.ValueNum FROM rt.RuntimeFieldValue rfv WHERE rfv.CacheKey = 42 AND rfv.TableId = 80 AND rfv.Fid = 14 AND rfv.RecordId = Id)");
        RuntimeCacheValues.IsStandIn(s).Should().BeTrue();
    }

    [Fact]
    public void StandIn_ALookupOfAReference_IsReadAsANumberFromTheCache()
    {
        // The saved filter of the Activity By Rep report: a lookup of a lookup whose result is a Reference (the parent's Record ID#).
        var lookup = new AppField
        {
            Id = 1020, AppTableId = 80, Fid = 20, TypeCode = "Lookup", Name = "Related group",
            Settings = JsonSerializer.Serialize(new { SourceTableId = 99, ReferenceFid = 6, SourceFid = 13, SourceTypeCode = "Lookup", ResultTypeCode = "Reference" })
        };

        RuntimeCacheValues.Column(RuntimeCacheValues.ValueType(lookup)).Should().Be("ValueNum");
        var s = RuntimeCacheValues.StandIn(lookup, cacheKey: 0)!;
        s.TypeCode.Should().Be("Reference");
        s.PhysicalColumnName.Should().Be(
            "(SELECT rfv.ValueNum FROM rt.RuntimeFieldValue rfv WHERE rfv.CacheKey = 0 AND rfv.TableId = 80 AND rfv.Fid = 20 AND rfv.RecordId = Id)");
        RuntimeCacheValues.IsStandIn(s).Should().BeTrue();
    }

    [Fact]
    public void ToValue_AReferenceValue_IsKeptAsAWholeNumber()
    {
        RuntimeCacheValues.ToValue(1, 1L, "ValueNum").Num.Should().Be(1m);
        RuntimeCacheValues.ToValue(1, 4_000_000_123L, "ValueNum").Num.Should().Be(4_000_000_123m);
        RuntimeCacheValues.ToValue(1, "27", "ValueNum").Num.Should().Be(27m);
        RuntimeCacheValues.ToValue(1, null, "ValueNum").Num.Should().BeNull();
    }

    [Fact]
    public void Substitute_ReplacesOnlyReadyFields()
    {
        var fields = new List<AppField> { Formula(14, "Formula_Number", "1"), Formula(15, "Formula_Text", "\"a\"") };

        var result = RuntimeCacheValues.Substitute(fields, new Dictionary<int, long> { [15] = 0 });

        result[0].Should().BeSameAs(fields[0]);
        RuntimeCacheValues.IsStandIn(result[1]).Should().BeTrue();
        RuntimeCacheValues.Substitute(fields, new Dictionary<int, long>()).Should().BeSameAs(fields);
    }


    [Fact]
    public void ForSummary_SwapsReadyRowGroupsSeriesAndFields()
    {
        var grouped = Formula(14, "Formula_Text", "\"a\"");
        var plain = new AppField { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Text", Name = "F1" };
        var sql = new SummarySqlFields([plain, grouped], [(grouped, "EqualValues")], grouped);

        var result = RuntimeCacheValues.ForSummary(sql, new Dictionary<int, long> { [14] = 0 });

        RuntimeCacheValues.IsStandIn(result.RowGroups[0].Field).Should().BeTrue();
        result.RowGroups[0].Mode.Should().Be("EqualValues");
        RuntimeCacheValues.IsStandIn(result.Series!).Should().BeTrue();
        result.Fields[0].Should().BeSameAs(plain);
        RuntimeCacheValues.IsStandIn(result.Fields[1]).Should().BeTrue();
    }
    // ── builder ────────────────────────────────────────────────────────────────────────────────────────

    private readonly IRecordRepository _records = Substitute.For<IRecordRepository>();
    private readonly IRelationalProjector _relational = Substitute.For<IRelationalProjector>();
    private readonly IFormulaProjector _formulas = Substitute.For<IFormulaProjector>();
    private readonly IRuntimeFieldCacheStore _store = Substitute.For<IRuntimeFieldCacheStore>();

    private RuntimeCacheBuilder Builder(bool enabled = true, int batchSize = 100) => new(
        Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IReportRepository>(), _records,
        _relational, _formulas, Substitute.For<IMaterializedFieldState>(), _store,
        Options.Create(new RuntimeCacheOptions { Enabled = enabled, BatchSize = batchSize }), NullLogger<RuntimeCacheBuilder>.Instance);

    [Fact]
    public async Task BuildFieldAsync_WorksOutEveryRecordInBatchesAndMarksItReady()
    {
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        IReadOnlyDictionary<string, object?> Row(long id) => new Dictionary<string, object?> { ["Id"] = id, ["f_1"] = (decimal)id };
        var batch1 = Enumerable.Range(1, 100).Select(i => Row(i)).ToList();
        var batch2 = Enumerable.Range(101, 50).Select(i => Row(i)).ToList();
        _store.TryStartAsync(0, 80, 14, field.Id, Arg.Any<CancellationToken>()).Returns(true);
        _records.ListBatchAfterIdAsync(table, Arg.Any<IReadOnlyList<AppField>>(), 0, 100, Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>()).Returns(batch1);
        _records.ListBatchAfterIdAsync(table, Arg.Any<IReadOnlyList<AppField>>(), 100, 100, Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>()).Returns(batch2);
        _relational.ProjectAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());
        _formulas.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IEnumerable<long>>()).Returns(new HashSet<long> { 1 });
        _formulas.Project(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>?>(), Arg.Any<AppTable?>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(1)
                .Select(r => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?> { [14] = (decimal)r["f_1"]! * 2 }).ToList());
        var written = new List<RuntimeCacheValue>();
        _store.WriteAsync(0, 80, 14, Arg.Do<IReadOnlyList<RuntimeCacheValue>>(written.AddRange), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var ok = await Builder().BuildFieldAsync(table, fields, field, cacheKey: 0);

        ok.Should().BeTrue();
        written.Should().HaveCount(150);
        written.Single(v => v.RecordId == 120).Num.Should().Be(240m);
        await _store.Received(1).FinishAsync(0, 80, 14, true, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BuildFieldAsync_AnotherBuilderHasIt_DoesNothing()
    {
        var field = Formula(14, "Formula_Number", "1");
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(false);

        (await Builder().BuildFieldAsync(new AppTable { Id = 80 }, [field], field, 0)).Should().BeFalse();

        await _store.DidNotReceive().FinishAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BuildFieldAsync_ReadFails_MarksItFailed()
    {
        var table = new AppTable { Id = 80 };
        var field = Formula(14, "Formula_Number", "1");
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(true);
        _records.ListBatchAfterIdAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<FilterGroup?>(), Arg.Any<long?>(),
            Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>())
            .Returns<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(_ => throw new InvalidOperationException("boom"));

        (await Builder().BuildFieldAsync(table, [field], field, 0)).Should().BeFalse();

        await _store.Received(1).FinishAsync(0, 80, 14, false, "boom", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WarmAppAsync_CacheSwitchedOff_DoesNothing() =>
        (await Builder(enabled: false).WarmAppAsync(1, 9)).Should().Be(0);

    // ── Several workers over id ranges ────────────────────────────────────────────────────

    private static IReadOnlyDictionary<string, object?> NumberRow(long id) => new Dictionary<string, object?> { ["Id"] = id, ["f_1"] = (decimal)id };

    /// <summary>A repository over ids 1..count that answers a range read like the real one: Id above afterId, up to upToId, at most a batch.</summary>
    private static IRecordRepository RangeRepo(int count, int delayMs = 0)
    {
        var repo = Substitute.For<IRecordRepository>();
        repo.ListBatchAfterIdAsync(default!, default!, default, default, default, default, default, default, default).ReturnsForAnyArgs(async ci =>
        {
            if (delayMs > 0) await Task.Delay(delayMs);   // a read that takes a while, so the workers really overlap
            var (after, size, upTo) = (ci.ArgAt<long>(2), ci.ArgAt<int>(3), ci.ArgAt<long?>(8));
            return (IReadOnlyList<IReadOnlyDictionary<string, object?>>)
                Enumerable.Range(1, count).Select(i => (long)i).Where(i => i > after && (upTo is null || i <= upTo)).Take(size).Select(NumberRow).ToList();
        });
        repo.GetIdBoundsAsync(default!, default).ReturnsForAnyArgs(Task.FromResult<(long Min, long Max)?>((1, count)));
        return repo;
    }

    private static (IRelationalProjector Relational, IFormulaProjector Formulas) Projectors()
    {
        var relational = Substitute.For<IRelationalProjector>();
        relational.ProjectAsync(default!, default!, default!, default).ReturnsForAnyArgs(ci =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(
                ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList()));
        var formulas = Substitute.For<IFormulaProjector>();
        formulas.GetFormulaDependencies(default!, default!).ReturnsForAnyArgs(new HashSet<long> { 1 });
        formulas.Project(default!, default!, default, default).ReturnsForAnyArgs(ci =>
            ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(1)
                .Select(r => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?> { [14] = (decimal)r["f_1"]! * 2 }).ToList());
        return (relational, formulas);
    }

    private RuntimeCacheBuilder BuilderWithWorkers(IRecordRepository mainRepo, IReportWorkerFactory? factory, ReportSummaryOptions summary, ISummaryResourceMonitor? monitor = null,
        RuntimeCacheOptions? cacheOptions = null, RuntimeBuildLimiter? limiter = null)
    {
        var (relational, formulas) = Projectors();
        return new RuntimeCacheBuilder(
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IReportRepository>(), mainRepo,
            relational, formulas, Substitute.For<IMaterializedFieldState>(), _store,
            Options.Create(cacheOptions ?? new RuntimeCacheOptions { Enabled = true, BatchSize = 100 }), NullLogger<RuntimeCacheBuilder>.Instance,
            factory, monitor, Options.Create(summary), null, limiter);
    }

    /// <summary>A range repository that also notes how many reads run at once and the largest batch asked for.</summary>
    private static IRecordRepository WatchedRepo(int count, int delayMs, Action<int> reading, Action<int> batchAsked)
    {
        var repo = Substitute.For<IRecordRepository>();
        repo.ListBatchAfterIdAsync(default!, default!, default, default, default, default, default, default, default).ReturnsForAnyArgs(async ci =>
        {
            var (after, size, upTo) = (ci.ArgAt<long>(2), ci.ArgAt<int>(3), ci.ArgAt<long?>(8));
            batchAsked(size);
            reading(+1);
            await Task.Delay(delayMs);
            reading(-1);
            return (IReadOnlyList<IReadOnlyDictionary<string, object?>>)
                Enumerable.Range(1, count).Select(i => (long)i).Where(i => i > after && (upTo is null || i <= upTo)).Take(size).Select(NumberRow).ToList();
        });
        repo.GetIdBoundsAsync(default!, default).ReturnsForAnyArgs(Task.FromResult<(long Min, long Max)?>((1, count)));
        return repo;
    }

    [Fact]
    public async Task BuildFieldAsync_TwoBuildsAtOnce_NeverWorkMoreRangesThanTheProcessLimit()
    {
        const int count = 900;   // ranges of 100 ids: 9 ranges for each build
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(true);
        var running = 0;
        var peak = 0;
        void Reading(int delta)
        {
            var now = Interlocked.Add(ref running, delta);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
        }
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => { var (r, f) = Projectors(); return new SummaryWorker(WatchedRepo(count, 30, Reading, _ => { }), r, f); });
        var cache = new RuntimeCacheOptions { Enabled = true, BatchSize = 100, ParallelBatchSize = 100, MaxWorkers = 2 };
        var limiter = new RuntimeBuildLimiter(() => 10, TimeSpan.FromMilliseconds(10));
        var summary = new ReportSummaryOptions { ParallelWorkers = 8, RangeIds = 100 };   // asks for 8 workers: capped to 2 per build

        // The report's own job and the app-wide job, side by side, with one limiter between them.
        var results = await Task.WhenAll(
            BuilderWithWorkers(RangeRepo(count), factory, summary, null, cache, limiter).BuildFieldAsync(table, fields, field, cacheKey: 0),
            BuilderWithWorkers(RangeRepo(count), factory, summary, null, cache, limiter).BuildFieldAsync(table, fields, field, cacheKey: 1));

        results.Should().OnlyContain(r => r);
        peak.Should().BeInRange(1, 2, "two builds of two workers each still work at most 2 ranges at a time");
        limiter.Active.Should().Be(0);
    }

    [Fact]
    public void TheBuilderOptions_KeepTheFullBatchAndTheUsualCeiling_ByDefault()
    {
        var options = new RuntimeCacheOptions();

        options.BatchSize.Should().Be(5000);
        options.ParallelBatchSize.Should().Be(0, "0 = the same batch size as one worker: automatic mode is not slowed by smaller batches");
        options.MaxWorkers.Should().Be(8, "the ceiling of automatic mode, not a lower cap");
    }

    [Fact]
    public async Task BuildFieldAsync_ByDefault_SeveralWorkersKeepTheFullBatchSize()
    {
        const int count = 12_000;   // ranges are at least one batch (5,000 ids): three ranges for three workers
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(true);
        var sizes = new System.Collections.Concurrent.ConcurrentBag<int>();
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => { var (r, f) = Projectors(); return new SummaryWorker(WatchedRepo(count, 0, _ => { }, sizes.Add), r, f); });
        var cache = new RuntimeCacheOptions { Enabled = true, BatchSize = 5000 };   // ParallelBatchSize and MaxWorkers as shipped

        await BuilderWithWorkers(RangeRepo(count), factory, new ReportSummaryOptions { ParallelWorkers = 3, RangeIds = 100 }, null, cache).BuildFieldAsync(table, fields, field, 0);

        sizes.Should().NotBeEmpty().And.OnlyContain(s => s == 5000);
    }

    [Fact]
    public async Task BuildFieldAsync_WhileSeveralWorkersRun_ReadsSmallerBatchesThanOneWorkerDoes()
    {
        const int count = 450;
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(true);
        var parallelSizes = new System.Collections.Concurrent.ConcurrentBag<int>();
        var sequentialSizes = new System.Collections.Concurrent.ConcurrentBag<int>();
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => { var (r, f) = Projectors(); return new SummaryWorker(WatchedRepo(count, 0, _ => { }, parallelSizes.Add), r, f); });
        var cache = new RuntimeCacheOptions { Enabled = true, BatchSize = 5000, ParallelBatchSize = 100 };

        await BuilderWithWorkers(RangeRepo(count), factory, new ReportSummaryOptions { ParallelWorkers = 3, RangeIds = 100 }, null, cache).BuildFieldAsync(table, fields, field, 0);
        await BuilderWithWorkers(WatchedRepo(count, 0, _ => { }, sequentialSizes.Add), factory, new ReportSummaryOptions { ParallelWorkers = 1 }, null, cache).BuildFieldAsync(table, fields, field, 0);

        parallelSizes.Should().NotBeEmpty().And.OnlyContain(s => s <= 100, "several workers share the memory: a batch is ParallelBatchSize at most");
        sequentialSizes.Should().Contain(5000, "a single worker keeps the full batch size");
    }

    [Fact]
    public async Task BuildFieldAsync_SeveralWorkers_WorkOutEveryRecordOnce_AndTheRunningTotalEndsAtTheCount()
    {
        const int count = 450;   // ranges of 100 ids: 5 ranges, 3 workers
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        _store.TryStartAsync(0, 80, 14, field.Id, Arg.Any<CancellationToken>()).Returns(true);
        var ids = new System.Collections.Concurrent.ConcurrentBag<long>();
        var totals = new System.Collections.Concurrent.ConcurrentBag<int>();
        _store.WriteAsync(0, 80, 14, Arg.Do<IReadOnlyList<RuntimeCacheValue>>(v => { foreach (var x in v) ids.Add(x.RecordId); }), Arg.Do<int>(totals.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => { var (r, f) = Projectors(); return new SummaryWorker(RangeRepo(count), r, f); });

        var ok = await BuilderWithWorkers(RangeRepo(count), factory, new ReportSummaryOptions { ParallelWorkers = 3, RangeIds = 100 })
            .BuildFieldAsync(table, fields, field, cacheKey: 0);

        ok.Should().BeTrue();
        ids.OrderBy(i => i).Should().Equal(Enumerable.Range(1, count).Select(i => (long)i), "no record is worked out twice or missed");
        totals.Max().Should().Be(count);
        totals.Should().OnlyContain(t => t <= count);
        factory.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IReportWorkerFactory.Create)).Should().BeInRange(1, 3);
        await _store.Received(1).FinishAsync(0, 80, 14, true, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BuildFieldAsync_OneWorkerOrNoFactory_ReadsSequentiallyAsBefore()
    {
        const int count = 450;
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        _store.TryStartAsync(0, 80, 14, field.Id, Arg.Any<CancellationToken>()).Returns(true);
        var written = new System.Collections.Concurrent.ConcurrentBag<long>();
        _store.WriteAsync(0, 80, 14, Arg.Do<IReadOnlyList<RuntimeCacheValue>>(v => { foreach (var x in v) written.Add(x.RecordId); }), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var factory = Substitute.For<IReportWorkerFactory>();

        await BuilderWithWorkers(RangeRepo(count), factory, new ReportSummaryOptions { ParallelWorkers = 1 }).BuildFieldAsync(table, fields, field, 0);
        await BuilderWithWorkers(RangeRepo(count), null, new ReportSummaryOptions { ParallelWorkers = 0 }).BuildFieldAsync(table, fields, field, 0);

        factory.DidNotReceiveWithAnyArgs().Create();
        written.Should().HaveCount(count * 2);
    }

    [Fact]
    public async Task BuildFieldAsync_AutomaticMode_AsksTheMonitorHowManyMayWork()
    {
        const int count = 450;
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        _store.TryStartAsync(0, 80, 14, field.Id, Arg.Any<CancellationToken>()).Returns(true);
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => { var (r, f) = Projectors(); return new SummaryWorker(RangeRepo(count, delayMs: 60), r, f); });
        var monitor = Substitute.For<ISummaryResourceMonitor>();
        monitor.AllowedWorkers(default, default).ReturnsForAnyArgs(2);

        await BuilderWithWorkers(RangeRepo(count), factory, new ReportSummaryOptions { ParallelWorkers = 0, RangeIds = 100 }, monitor)
            .BuildFieldAsync(table, fields, field, 0);

        monitor.ReceivedWithAnyArgs().AllowedWorkers(default, default);
    }

    // ── A priority job builds only the asking report's fields ─────────────────────────────

    [Fact]
    public async Task WarmAppAsync_ForOneReport_BuildsOnlyTheFieldsThatReportUses()
    {
        var table = new AppTable { Id = 80, AppId = 1 };
        AppField Lookup(int fid) => new()
        {
            Id = 1000 + fid, AppTableId = 80, Fid = fid, TypeCode = "Lookup", Name = $"L{fid}",
            Settings = JsonSerializer.Serialize(new { SourceTableId = 99, ReferenceFid = 6, SourceFid = 7, SourceTypeCode = "Text", ResultTypeCode = "Text" })
        };
        Report FilteringOn(long reportId, long fid) => new()
        {
            Id = reportId, AppTableId = 80,
            Definition = JsonSerializer.Serialize(new ReportDefinition
            {
                FilterTree = new FilterGroup { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = "eq", Value = "x" } }] }
            })
        };
        var tables = Substitute.For<IAppTableRepository>();
        tables.ListByAppAsync(1, Arg.Any<CancellationToken>()).Returns(new List<AppTable> { table });
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        fieldRepo.ListByTableAsync(80, Arg.Any<CancellationToken>()).Returns(new List<AppField> { Lookup(30), Lookup(31) });
        var reports = Substitute.For<IReportRepository>();
        reports.ListAllByAppAsync(1, Arg.Any<CancellationToken>()).Returns(new List<Report> { FilteringOn(5, 30), FilteringOn(6, 31) });
        var materialized = Substitute.For<IMaterializedFieldState>();
        materialized.RuntimeFieldIdsAsync(Arg.Any<CancellationToken>()).Returns(new HashSet<long> { 1030, 1031 });
        _store.StatesAsync(80, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<(long, int), RuntimeCacheStatus>());
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(false);
        var (relational, formulas) = Projectors();
        RuntimeCacheBuilder NewBuilder() => new(tables, fieldRepo, reports, _records, relational, formulas, materialized, _store,
            Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheBuilder>.Instance);

        await NewBuilder().WarmAppAsync(1, 9, reportId: 5);

        await _store.Received().TryStartAsync(0, 80, 30, 1030, Arg.Any<CancellationToken>());
        await _store.DidNotReceive().TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), 31, Arg.Any<long>(), Arg.Any<CancellationToken>());

        _store.ClearReceivedCalls();
        await NewBuilder().WarmAppAsync(1, 9);

        await _store.Received().TryStartAsync(0, 80, 30, 1030, Arg.Any<CancellationToken>());
        await _store.Received().TryStartAsync(0, 80, 31, 1031, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WarmAppAsync_AFieldLeftBuilding_IsOfferedAgain_SoABuildThatDiedCanBeTakenOver()
    {
        var table = new AppTable { Id = 80, AppId = 1 };
        AppField Lookup(int fid) => new()
        {
            Id = 1000 + fid, AppTableId = 80, Fid = fid, TypeCode = "Lookup", Name = $"L{fid}",
            Settings = JsonSerializer.Serialize(new { SourceTableId = 99, ReferenceFid = 6, SourceFid = 7, SourceTypeCode = "Text", ResultTypeCode = "Text" })
        };
        var report = new Report
        {
            Id = 5, AppTableId = 80,
            Definition = JsonSerializer.Serialize(new ReportDefinition
            {
                FilterTree = new FilterGroup
                {
                    Nodes =
                    [
                        new FilterNode { Condition = new FilterCondition { FieldId = 30, Operator = "eq", Value = "x" } },
                        new FilterNode { Condition = new FilterCondition { FieldId = 31, Operator = "eq", Value = "x" } }
                    ]
                }
            })
        };
        var tables = Substitute.For<IAppTableRepository>();
        tables.ListByAppAsync(1, Arg.Any<CancellationToken>()).Returns(new List<AppTable> { table });
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        fieldRepo.ListByTableAsync(80, Arg.Any<CancellationToken>()).Returns(new List<AppField> { Lookup(30), Lookup(31) });
        var reports = Substitute.For<IReportRepository>();
        reports.ListAllByAppAsync(1, Arg.Any<CancellationToken>()).Returns(new List<Report> { report });
        var materialized = Substitute.For<IMaterializedFieldState>();
        materialized.RuntimeFieldIdsAsync(Arg.Any<CancellationToken>()).Returns(new HashSet<long> { 1030, 1031 });
        // Field 30 was left Building by a build whose instance was killed; field 31 is Ready.
        _store.StatesAsync(80, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<(long, int), RuntimeCacheStatus>
        {
            [(0, 30)] = RuntimeCacheStatus.Building, [(0, 31)] = RuntimeCacheStatus.Ready
        });
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(false);
        var (relational, formulas) = Projectors();
        var builder = new RuntimeCacheBuilder(tables, fieldRepo, reports, _records, relational, formulas, materialized, _store,
            Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheBuilder>.Instance);

        await builder.WarmAppAsync(1, 9, reportId: 5);

        await _store.Received().TryStartAsync(0, 80, 30, 1030, Arg.Any<CancellationToken>());   // the store decides: stale = taken over, live = refused
        await _store.DidNotReceive().TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), 31, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    // ── P6: data update → cache update ─────────────────────────────────────────────────────────────────

    private const long Child = 81, Parent = 80;

    private static AppField LookupField() => new()
    {
        Id = 7020, AppTableId = Child, Fid = 20, TypeCode = "Lookup", Name = "Parent name",
        Settings = JsonSerializer.Serialize(new { SourceTableId = Parent, ReferenceFid = 6, SourceFid = 7, SourceTypeCode = "Text", ResultTypeCode = "Text" })
    };

    private static AppField SummaryField() => new()
    {
        Id = 7021, AppTableId = Parent, Fid = 21, TypeCode = "Summary", Name = "Child count",
        Settings = JsonSerializer.Serialize(new { ChildTableId = Child, ReferenceFid = 6, Function = "Count", ResultTypeCode = "Number" })
    };

    [Fact]
    public async Task AffectedIds_SameTableChange_IsTheChangedRecords()
    {
        var ids = await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, Child, 5, null), new(2, Child, 6, null)], default);

        ids.Should().BeEquivalentTo([5L, 6L]);
    }

    [Fact]
    public async Task AffectedIds_ParentChangeForALookup_IsItsChildren()
    {
        _store.IdsWhereAsync(Child, 6, Arg.Is<IReadOnlyCollection<long>>(v => v.SequenceEqual(new[] { 100L })), Arg.Any<CancellationToken>())
            .Returns(new List<long> { 5, 9 });

        var ids = await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, Parent, 100, null)], default);

        ids.Should().BeEquivalentTo([5L, 9L]);
    }

    [Fact]
    public async Task AffectedIds_ChildChangeForASummary_IsItsParentsNowAndBeforeAMove()
    {
        _store.ColumnValuesAsync(Child, 6, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(new List<long> { 100 });

        var ids = await Builder().AffectedIdsAsync(new AppTable { Id = Parent }, SummaryField(),
            [new(1, Child, 5, new Dictionary<int, long?> { [6] = 200 })], default);

        ids.Should().BeEquivalentTo([100L, 200L]);
    }

    [Fact]
    public async Task AffectedIds_WholeTableChangeOrDeeperChain_MeansRebuild()
    {
        (await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, Child, null, null)], default)).Should().BeNull();
        (await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, 999, 3, null)], default)).Should().BeNull();
    }

    [Fact]
    public async Task Refresh_RecomputesTheAffectedRecordsAndRemovesTheChanges()
    {
        var table = new AppTable { Id = Child };
        var field = LookupField();
        var fields = new List<AppField> { new() { Id = 7006, AppTableId = Child, Fid = 6, TypeCode = "Reference", Name = "Ref" }, field };
        var tables = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        tables.GetByIdAsync(Child, Arg.Any<CancellationToken>()).Returns(table);
        fieldRepo.ListByTableAsync(Child, Arg.Any<CancellationToken>()).Returns(fields);
        _store.PendingChangesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<RuntimeCacheChange> { new(11, Child, 5, null), new(12, Child, 6, null) });
        _store.FieldsReadingAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RuntimeCachedField> { new(0, Child, 20, field.Id, RuntimeCacheStatus.Ready) });
        // Record 6 was deleted: only 5 comes back.
        _records.GetRowsByIdsAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>> { [5] = new Dictionary<string, object?> { ["Id"] = 5L } });
        _relational.ProjectAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());
        _formulas.Project(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>?>(), Arg.Any<AppTable?>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(1)
                .Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?> { [20] = "Acme" }).ToList());
        var builder = new RuntimeCacheBuilder(tables, fieldRepo, Substitute.For<IReportRepository>(), _records, _relational, _formulas,
            Substitute.For<IMaterializedFieldState>(), _store, Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheBuilder>.Instance);

        (await builder.RefreshAsync()).Should().Be(2);

        await _store.Received(1).ReplaceAsync(0, Child, 20,
            Arg.Is<IReadOnlyCollection<long>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { 5L, 6L })),
            Arg.Is<IReadOnlyList<RuntimeCacheValue>>(v => v.Count == 1 && v[0].RecordId == 5 && v[0].Text == "Acme"), Arg.Any<CancellationToken>());
        await _store.Received(1).DeleteChangesAsync(Arg.Is<IReadOnlyCollection<long>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { 11L, 12L })), Arg.Any<CancellationToken>());
        await _store.DidNotReceive().MarkStaleAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refresh_PerUserValue_IsMarkedStaleNotRecomputed()
    {
        var tables = Substitute.For<IAppTableRepository>();
        tables.GetByIdAsync(Child, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = Child });
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        fieldRepo.ListByTableAsync(Child, Arg.Any<CancellationToken>()).Returns(new List<AppField> { LookupField() });
        _store.PendingChangesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<RuntimeCacheChange> { new(11, Child, 5, null) });
        _store.FieldsReadingAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RuntimeCachedField> { new(42, Child, 20, 7020, RuntimeCacheStatus.Ready) });
        var builder = new RuntimeCacheBuilder(tables, fieldRepo, Substitute.For<IReportRepository>(), _records, _relational, _formulas,
            Substitute.For<IMaterializedFieldState>(), _store, Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheBuilder>.Instance);

        await builder.RefreshAsync();

        await _store.Received(1).MarkStaleAsync(42, Child, 20, Arg.Any<CancellationToken>());
        await _store.DidNotReceive().ReplaceAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Any<IReadOnlyList<RuntimeCacheValue>>(), Arg.Any<CancellationToken>());
        await _store.DidNotReceive().TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }
}
