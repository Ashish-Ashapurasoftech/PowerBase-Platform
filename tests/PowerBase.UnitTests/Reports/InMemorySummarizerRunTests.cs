using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using Computed = System.Collections.Generic.IReadOnlyDictionary<long, object?>;
using Row = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// How the summary loop runs, with an in-memory table behind fake repositories: the next batch is read while the current one is
/// processed, a failure stops the read in flight, and several workers over id ranges give the same groups as one.
/// </summary>
public class InMemorySummarizerRunTests
{
    private const int BatchSize = 500;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static AppField F(int fid, string type, bool system = false) =>
        new() { Id = fid, Fid = fid, Name = $"F{fid}", TypeCode = type, IsSystem = system };

    private static readonly List<AppField> Fields = [F(1, "DateTime", system: true), F(20, "Text"), F(21, "Number")];
    private static readonly AppTable Table = new() { Id = 1, AppId = 1 };

    /// <summary>Ids 1..count; the group is the id modulo 7, except the last 200 rows, which are the only ones in group "late".</summary>
    private static List<Dictionary<string, object?>> Data(int count) =>
        Enumerable.Range(1, count).Select(id => new Dictionary<string, object?>
        {
            ["Id"] = (long)id,
            ["f_20"] = id > count - 200 ? "late" : $"G{id % 7}",
            ["f_21"] = id % 11 == 0 ? null : (object)((id % 13) * 1.5m),
        }).ToList();

    private delegate Task<IReadOnlyList<Row>> ReadBatch(long afterId, long? upToId, CancellationToken ct);

    private static IRecordRepository Repo(IReadOnlyList<Dictionary<string, object?>> data, ReadBatch? read = null)
    {
        read ??= (after, upTo, _) => Task.FromResult<IReadOnlyList<Row>>(data
            .Where(r => (long)r["Id"]! > after && (upTo is null || (long)r["Id"]! <= upTo)).Take(BatchSize).Cast<Row>().ToList());

        var repo = Substitute.For<IRecordRepository>();
        repo.ListBatchAfterIdAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<FilterGroup?>(),
                Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>())
            .Returns(ci => read(ci.ArgAt<long>(2), ci.ArgAt<long?>(8), ci.ArgAt<CancellationToken>(6)));
        repo.GetIdBoundsAsync(Arg.Any<AppTable>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<(long Min, long Max)?>(data.Count == 0 ? null : ((long)data[0]["Id"]!, (long)data[^1]["Id"]!)));
        return repo;
    }

    private static IRelationalProjector Relational(Func<IReadOnlyList<Row>, Task>? beforeProjecting = null)
    {
        var relational = Substitute.For<IRelationalProjector>();
        relational.ProjectAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<Row>>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var rows = ci.ArgAt<IReadOnlyList<Row>>(2);
                if (beforeProjecting is not null) await beforeProjecting(rows);
                return (IReadOnlyList<Computed>)rows.Select(_ => (Computed)new Dictionary<long, object?>()).ToList();
            });
        return relational;
    }

    private static IFormulaProjector Formulas()
    {
        var formulas = Substitute.For<IFormulaProjector>();
        formulas.ProjectAsync(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<Row>>(), Arg.Any<IReadOnlyList<Computed>?>(), Arg.Any<AppTable?>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<IReadOnlyList<Computed>>(2)));
        return formulas;
    }

    private static readonly SummaryAggregation[] AllFunctions =
        new[] { "Sum", "Avg", "Min", "Max", "StdDev", "Median", "DistinctCount" }.Select(f => new SummaryAggregation { FieldId = 21, Function = f }).ToArray();

    private static Task<IReadOnlyList<Row>> RunAsync(
        IRecordRepository repo, IRelationalProjector relational, IFormulaProjector formulas,
        InMemorySummarizer.SummaryRunSettings? settings = null, CancellationToken ct = default) =>
        InMemorySummarizer.SummarizeAsync(repo, relational, formulas, Table, [(Fields[1], "EqualValues")], AllFunctions, Fields,
            filterTree: null, restrictToCreatedBy: null, seriesField: null, seriesMode: "EqualValues", sort: null, ct, settings);

    // ── Reading ahead ───────────────────────────────────────────────────────────

    [Fact]
    public async Task TheNextBatchIsReadWhileTheCurrentOneIsStillBeingProjected()
    {
        var secondReadAsked = new TaskCompletionSource();
        var repo = Repo(Data(1100), (after, upTo, ct) =>
        {
            if (after == BatchSize) secondReadAsked.TrySetResult();
            return Task.FromResult<IReadOnlyList<Row>>(Data(1100).Where(r => (long)r["Id"]! > after).Take(BatchSize).Cast<Row>().ToList());
        });

        // The first batch cannot finish projecting until the read of the second has been asked for: with no read-ahead this times out.
        var relational = Relational(async rows =>
        {
            if ((long)rows[0]["Id"]! == 1) await secondReadAsked.Task.WaitAsync(Wait);
        });

        var result = await RunAsync(repo, relational, Formulas()).WaitAsync(Wait);

        result.Sum(r => (long)r["Count"]!).Should().Be(1100);
    }

    [Fact]
    public async Task WhenProcessingFails_TheReadInFlightIsCancelled_AndTheFailureIsWhatComesOut()
    {
        var secondReadAsked = new TaskCompletionSource();
        CancellationToken secondReadToken = default;
        var repo = Repo(Data(1100), async (after, upTo, ct) =>
        {
            if (after == 0) return Data(1100).Take(BatchSize).Cast<Row>().ToList();
            secondReadToken = ct;
            secondReadAsked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);   // a slow read that only the cancellation ends
            return [];
        });
        var relational = Relational(async _ =>
        {
            await secondReadAsked.Task.WaitAsync(Wait);
            throw new InvalidOperationException("boom");
        });

        var act = () => RunAsync(repo, relational, Formulas()).WaitAsync(Wait);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        secondReadToken.IsCancellationRequested.Should().BeTrue("a read nobody will use must not keep running");
    }

    [Fact]
    public async Task ACancelledRunStopsAndReportsCancelled()
    {
        using var cts = new CancellationTokenSource();
        var repo = Repo(Data(1100));
        var relational = Relational(_ => { cts.Cancel(); return Task.CompletedTask; });

        var act = () => RunAsync(repo, relational, Formulas(), ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── Workers over id ranges ──────────────────────────────────────────────────

    [Fact]
    public async Task SeveralWorkersOverIdRanges_GiveTheSameGroupsAsOneWorker()
    {
        var data = Data(2000);
        var repo = Repo(data);
        var relational = Relational();
        var formulas = Formulas();

        var sequential = await RunAsync(repo, relational, formulas);

        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => new SummaryWorker(Repo(data), Relational(), Formulas()));
        var parallel = await RunAsync(repo, relational, formulas,
            new InMemorySummarizer.SummaryRunSettings(null, factory, new ReportSummaryOptions { ParallelWorkers = 3, RangeIds = BatchSize }));

        // 4 ranges of 500 ids, 3 workers: a worker starts its scope only when it takes a range, so a fast one may leave another idle.
        factory.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IReportWorkerFactory.Create)).Should().BeInRange(1, 3);
        parallel.Should().HaveCount(sequential.Count);
        for (var i = 0; i < sequential.Count; i++)
        {
            parallel[i].Keys.Should().BeEquivalentTo(sequential[i].Keys);
            foreach (var key in sequential[i].Keys)
            {
                var (expected, actual) = (sequential[i][key], parallel[i][key]);
                if (expected is double e) ((double)actual!).Should().BeApproximately(e, 1e-9, $"{key} of group {sequential[i]["GroupValue0"]}");
                else actual.Should().Be(expected, $"{key} of group {sequential[i]["GroupValue0"]}");
            }
        }
        parallel.Select(r => r["GroupValue0"]).Should().Contain("late", "a group only the last worker saw is kept");
    }

    [Fact]
    public async Task EveryWorkerReadsOnlyItsOwnRange_AndTogetherTheyReadEveryRowOnce()
    {
        var data = Data(2000);
        var seen = new List<long>();
        var upTos = new List<long?>();
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => new SummaryWorker(Repo(data, (after, upTo, _) =>
        {
            var batch = data.Where(r => (long)r["Id"]! > after && (upTo is null || (long)r["Id"]! <= upTo)).Take(BatchSize).ToList();
            lock (seen) { seen.AddRange(batch.Select(r => (long)r["Id"]!)); upTos.Add(upTo); }
            return Task.FromResult<IReadOnlyList<Row>>(batch.Cast<Row>().ToList());
        }), Relational(), Formulas()));

        await RunAsync(Repo(data), Relational(), Formulas(),
            new InMemorySummarizer.SummaryRunSettings(null, factory, new ReportSummaryOptions { ParallelWorkers = 4, RangeIds = BatchSize }));

        seen.Should().BeEquivalentTo(Enumerable.Range(1, 2000).Select(i => (long)i), "no row is read twice or missed");
        upTos.Should().OnlyContain(u => u != null, "a worker never reads past its range");
    }

    [Fact]
    public async Task OneWorkerFailing_StopsTheOthers_AndItsFailureComesOut()
    {
        var data = Data(2000);
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => new SummaryWorker(Repo(data), Relational(_ => throw new InvalidOperationException("worker failed")), Formulas()));

        var act = () => RunAsync(Repo(data), Relational(), Formulas(),
            new InMemorySummarizer.SummaryRunSettings(null, factory, new ReportSummaryOptions { ParallelWorkers = 3, RangeIds = BatchSize })).WaitAsync(Wait);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("worker failed");
    }

    [Fact]
    public async Task WithoutAFactory_OrWithOneWorker_TheRunIsSequential()
    {
        var data = Data(2000);
        var factory = Substitute.For<IReportWorkerFactory>();

        await RunAsync(Repo(data), Relational(), Formulas(), new InMemorySummarizer.SummaryRunSettings(null, null, new ReportSummaryOptions { ParallelWorkers = 4 }));
        await RunAsync(Repo(data), Relational(), Formulas(), new InMemorySummarizer.SummaryRunSettings(null, factory, new ReportSummaryOptions { ParallelWorkers = 1 }));

        factory.DidNotReceiveWithAnyArgs().Create();
    }

    [Fact]
    public async Task ASmallTableIsReadByOneWorker_EvenWhenManyAreAllowed()
    {
        var data = Data(300);
        var factory = Substitute.For<IReportWorkerFactory>();

        var result = await RunAsync(Repo(data), Relational(), Formulas(),
            new InMemorySummarizer.SummaryRunSettings(null, factory, new ReportSummaryOptions { ParallelWorkers = 4, RangeIds = 10_000 }));

        factory.DidNotReceiveWithAnyArgs().Create();
        result.Sum(r => (long)r["Count"]!).Should().Be(300);
    }

    // ── Automatic number of workers ─────────────────────────────────────────────

    /// <summary>Counts how many projections run at the same moment; each takes a little while so that workers really overlap.</summary>
    private sealed class Overlap
    {
        private int _now;
        public int Peak;
        public async Task Hold(IReadOnlyList<Row> _)
        {
            var n = Interlocked.Increment(ref _now);
            int seen;
            while (n > (seen = Volatile.Read(ref Peak)) && Interlocked.CompareExchange(ref Peak, n, seen) != seen) { }
            await Task.Delay(100);
            Interlocked.Decrement(ref _now);
        }
    }

    private static ISummaryResourceMonitor Allows(int workers)
    {
        var monitor = Substitute.For<ISummaryResourceMonitor>();
        monitor.AllowedWorkers(default, default).ReturnsForAnyArgs(workers);
        return monitor;
    }

    private static (IReportWorkerFactory Factory, Overlap Overlap) AutoFactory(List<Dictionary<string, object?>> data)
    {
        var overlap = new Overlap();
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ => new SummaryWorker(Repo(data), Relational(overlap.Hold), Formulas()));
        return (factory, overlap);
    }

    private static InMemorySummarizer.SummaryRunSettings Auto(IReportWorkerFactory factory, ISummaryResourceMonitor? monitor, int max = 8) =>
        new(null, factory, new ReportSummaryOptions { ParallelWorkers = 0, MaxAutoWorkers = max, RangeIds = BatchSize }, Monitor: monitor, TenantId: 7);

    [Fact]
    public async Task Auto_GivesTheSameGroupsAsOneWorker()
    {
        var data = Data(3000);
        var sequential = await RunAsync(Repo(data), Relational(), Formulas());
        var (factory, _) = AutoFactory(data);

        var auto = await RunAsync(Repo(data), Relational(), Formulas(), Auto(factory, Allows(3))).WaitAsync(Wait);

        auto.Select(r => r["GroupValue0"]).Should().Equal(sequential.Select(r => r["GroupValue0"]));
        auto.Select(r => r["Count"]).Should().Equal(sequential.Select(r => r["Count"]));
        auto.Sum(r => (long)r["Count"]!).Should().Be(3000);
    }

    [Fact]
    public async Task Auto_NeverRunsMoreWorkersAtOnceThanTheMonitorAllows()
    {
        var data = Data(4000);   // 8 ranges of 500 ids
        var (factory, overlap) = AutoFactory(data);

        await RunAsync(Repo(data), Relational(), Formulas(), Auto(factory, Allows(2))).WaitAsync(Wait);

        overlap.Peak.Should().Be(2);
        factory.ReceivedWithAnyArgs(2).Create();   // a worker that is held back never starts its scope
    }

    [Fact]
    public async Task Auto_UsesAsManyWorkersAsAreAllowed_UpToTheMaximum()
    {
        var data = Data(4000);
        var (factory, overlap) = AutoFactory(data);

        await RunAsync(Repo(data), Relational(), Formulas(), Auto(factory, Allows(8), max: 4)).WaitAsync(Wait);

        overlap.Peak.Should().Be(4, "the monitor allows eight, the setting caps it at four");
    }

    [Fact]
    public async Task Auto_WhenTheMonitorSaysOne_TheRunIsSequentialInEffect()
    {
        var data = Data(4000);
        var (factory, overlap) = AutoFactory(data);

        var result = await RunAsync(Repo(data), Relational(), Formulas(), Auto(factory, Allows(1))).WaitAsync(Wait);

        overlap.Peak.Should().Be(1, "worker 0 always works, the others wait");
        result.Sum(r => (long)r["Count"]!).Should().Be(4000);
    }

    [Fact]
    public async Task Auto_WithoutAMonitor_UsesTwoWorkers()
    {
        var data = Data(4000);
        var (factory, overlap) = AutoFactory(data);

        await RunAsync(Repo(data), Relational(), Formulas(), Auto(factory, null)).WaitAsync(Wait);

        overlap.Peak.Should().Be(2);
    }

    [Fact]
    public async Task Auto_WithoutAWorkerFactory_OnASmallTable_OrWithANumberAlreadySet_IsLeftAlone()
    {
        var data = Data(300);
        var factory = Substitute.For<IReportWorkerFactory>();
        var monitor = Substitute.For<ISummaryResourceMonitor>();

        await RunAsync(Repo(data), Relational(), Formulas(), new InMemorySummarizer.SummaryRunSettings(null, null, new ReportSummaryOptions { ParallelWorkers = 0 }, Monitor: monitor));
        await RunAsync(Repo(data), Relational(), Formulas(), Auto(factory, monitor));   // 300 ids: one range

        factory.DidNotReceiveWithAnyArgs().Create();
        monitor.DidNotReceiveWithAnyArgs().AllowedWorkers(default, default);
    }

    [Fact]
    public async Task AFixedNumber_IgnoresTheMonitor()
    {
        var data = Data(4000);
        var (factory, overlap) = AutoFactory(data);
        var monitor = Allows(1);

        await RunAsync(Repo(data), Relational(), Formulas(),
            new InMemorySummarizer.SummaryRunSettings(null, factory, new ReportSummaryOptions { ParallelWorkers = 3, RangeIds = BatchSize }, Monitor: monitor)).WaitAsync(Wait);

        overlap.Peak.Should().Be(3);
        monitor.DidNotReceiveWithAnyArgs().AllowedWorkers(default, default);
    }

    // ── Slow-run log ────────────────────────────────────────────────────────────

    private sealed class CaptureLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task ASlowRunIsLoggedWithWhereItsTimeWent()
    {
        var logger = new CaptureLogger();

        await RunAsync(Repo(Data(1100)), Relational(), Formulas(),
            new InMemorySummarizer.SummaryRunSettings(logger, null, new ReportSummaryOptions { SlowRunSeconds = 0.000001 }, Kind: "export"));

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("Slow export run").And.Contain("1100 rows in 3 batches").And.Contain("waiting for SQL");
    }

    [Fact]
    public async Task AFastRunIsNotLogged_AndASwitchedOffLogStaysQuiet()
    {
        var logger = new CaptureLogger();

        await RunAsync(Repo(Data(1100)), Relational(), Formulas(), new InMemorySummarizer.SummaryRunSettings(logger, null, new ReportSummaryOptions { SlowRunSeconds = 3600 }));
        await RunAsync(Repo(Data(1100)), Relational(), Formulas(), new InMemorySummarizer.SummaryRunSettings(logger, null, new ReportSummaryOptions { SlowRunSeconds = 0 }));

        logger.Entries.Should().BeEmpty();
    }
}
