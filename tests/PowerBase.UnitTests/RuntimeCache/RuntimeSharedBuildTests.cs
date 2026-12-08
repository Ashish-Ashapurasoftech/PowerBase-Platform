using System;
using System.Collections.Concurrent;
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

/// <summary>
/// The shared build: the id ranges of a field's build live in the database, so every API instance takes part, whoever got the request.
/// The ledger here behaves like the SQL of the real store (claim the next pending or expired range, complete, fail, progress).
/// </summary>
public class RuntimeSharedBuildTests
{
    private const long TableId = 80;
    private const int Fid = 14;
    private const int Count = 450;   // ranges of 100 ids: five of them

    private sealed class Row
    {
        public long After, UpTo;
        public int Status;      // 0 Pending, 1 Claimed, 2 Done, 3 Failed
        public bool Expired;
        public int Attempts, Records;
        public string? Error;
    }

    /// <summary>An in-memory stand-in for rt.RuntimeFieldBuildRange and the field's state row.</summary>
    private sealed class Ledger
    {
        private readonly object _lock = new();
        public List<Row> Rows { get; } = [];
        public RuntimeCacheStatus State { get; private set; } = RuntimeCacheStatus.Building;
        public int FinishedOk, FinishedFailed;
        public bool PlanWorks = true;
        public Action<List<Row>>? AfterPlan;
        public ConcurrentDictionary<long, byte> Written { get; } = new();
        public int WriteCount;

        public void Wire(IRuntimeFieldCacheStore store)
        {
            store.SharesRanges.Returns(true);
            store.IsEnabled.Returns(true);
            store.TryStartAsync(default, default, default, default, default).ReturnsForAnyArgs(true);
            store.PlanRangesAsync(default, default, default, default, default!, default).ReturnsForAnyArgs(ci =>
            {
                if (!PlanWorks) return Task.FromResult(false);
                lock (_lock)
                {
                    Rows.Clear();
                    foreach (var (after, upTo) in ci.ArgAt<IReadOnlyList<(long After, long UpTo)>>(4)) Rows.Add(new Row { After = after, UpTo = upTo });
                    AfterPlan?.Invoke(Rows);
                }
                return Task.FromResult(true);
            });
            store.ClaimRangeAsync(default!, default, default, default, default).ReturnsForAnyArgs(ci =>
            {
                var max = ci.ArgAt<int>(2);
                lock (_lock)
                {
                    if (State != RuntimeCacheStatus.Building) return Task.FromResult<RuntimeBuildRange?>(null);
                    var row = Rows.FirstOrDefault(r => r.Status == 0 || (r.Status == 1 && r.Expired && r.Attempts < max));
                    if (row is null) return Task.FromResult<RuntimeBuildRange?>(null);
                    row.Status = 1;
                    row.Expired = false;
                    row.Attempts++;
                    return Task.FromResult<RuntimeBuildRange?>(new RuntimeBuildRange(0, TableId, Fid, 9, row.After, row.UpTo, row.Attempts));
                }
            });
            store.CompleteRangeAsync(default!, default!, default, default, default).ReturnsForAnyArgs(ci =>
            {
                var range = ci.ArgAt<RuntimeBuildRange>(0);
                lock (_lock)
                {
                    var row = Rows.First(r => r.After == range.After);
                    row.Status = 2;
                    row.Records = ci.ArgAt<int>(2);
                    return Task.FromResult(ProgressLocked(ci.ArgAt<int>(3)));
                }
            });
            store.FailRangeAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(ci =>
            {
                var range = ci.ArgAt<RuntimeBuildRange>(0);
                var max = ci.ArgAt<int>(3);
                lock (_lock)
                {
                    var row = Rows.First(r => r.After == range.After);
                    row.Status = row.Attempts >= max ? 3 : 0;
                    row.Error = ci.ArgAt<string>(2);
                    return Task.FromResult(ProgressLocked(max));
                }
            });
            store.RangeProgressAsync(default, default, default, default, default).ReturnsForAnyArgs(ci =>
            {
                lock (_lock) return Task.FromResult(ProgressLocked(ci.ArgAt<int>(3)));
            });
            store.FinishAsync(default, default, default, default, default, default).ReturnsForAnyArgs(ci =>
            {
                lock (_lock)
                {
                    if (ci.ArgAt<bool>(3)) { State = RuntimeCacheStatus.Ready; FinishedOk++; }
                    else { State = RuntimeCacheStatus.Failed; FinishedFailed++; }
                }
                return Task.CompletedTask;
            });
            store.WriteAsync(default, default, default, default!, default, default).ReturnsForAnyArgs(ci =>
            {
                foreach (var v in ci.ArgAt<IReadOnlyList<RuntimeCacheValue>>(3))
                {
                    Written[v.RecordId] = 0;
                    Interlocked.Increment(ref WriteCount);
                }
                return Task.CompletedTask;
            });
            store.ClearRangeAsync(default!, default).ReturnsForAnyArgs(ci =>
            {
                var range = ci.ArgAt<RuntimeBuildRange>(0);
                foreach (var id in Written.Keys.Where(i => i > range.After && i <= range.UpTo)) Written.TryRemove(id, out _);
                return Task.CompletedTask;
            });
        }

        private RuntimeBuildProgress ProgressLocked(int maxAttempts)
        {
            bool Dead(Row r) => r.Status == 1 && r.Expired && r.Attempts >= maxAttempts;
            return new RuntimeBuildProgress(
                Rows.Count(r => r.Status == 0), Rows.Count(r => r.Status == 1 && !Dead(r)), Rows.Count(r => r.Status == 2),
                Rows.Count(r => r.Status == 3 || Dead(r)), Rows.Where(r => r.Status == 2).Sum(r => (long)r.Records),
                Rows.FirstOrDefault(r => r.Error is not null)?.Error, State);
        }
    }

    private static IReadOnlyDictionary<string, object?> NumberRow(long id) => new Dictionary<string, object?> { ["Id"] = id, ["f_1"] = (decimal)id };

    /// <summary>A repository over ids 1..Count answering a range read like the real one; <paramref name="reads"/> counts the batches it served.</summary>
    private static IRecordRepository Repo(Action reads, int delayMs = 0, Func<long?, bool>? failsFor = null)
    {
        var repo = Substitute.For<IRecordRepository>();
        repo.ListBatchAfterIdAsync(default!, default!, default, default, default, default, default, default, default).ReturnsForAnyArgs(async ci =>
        {
            var (after, size, upTo) = (ci.ArgAt<long>(2), ci.ArgAt<int>(3), ci.ArgAt<long?>(8));
            reads();
            if (delayMs > 0) await Task.Delay(delayMs);
            if (failsFor?.Invoke(upTo) == true) throw new InvalidOperationException("boom");
            return (IReadOnlyList<IReadOnlyDictionary<string, object?>>)
                Enumerable.Range(1, Count).Select(i => (long)i).Where(i => i > after && (upTo is null || i <= upTo)).Take(size).Select(NumberRow).ToList();
        });
        repo.GetIdBoundsAsync(default!, default).ReturnsForAnyArgs(Task.FromResult<(long Min, long Max)?>((1, Count)));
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
                .Select(r => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?> { [Fid] = (decimal)r["f_1"]! * 2 }).ToList());
        return (relational, formulas);
    }

    private static readonly AppTable Table = new() { Id = TableId, AppId = 1 };
    private static readonly AppField Source = new() { Id = 1, AppTableId = TableId, Fid = 1, TypeCode = "Number", Name = "F1" };
    private static readonly AppField Formula = new()
    {
        Id = 5000 + Fid, AppTableId = TableId, Fid = Fid, TypeCode = "Formula_Number", Name = "F14",
        Settings = JsonSerializer.Serialize(new { Expression = "[F1] * 2" })
    };
    private static readonly IReadOnlyList<AppField> Fields = [Source, Formula];

    private static RuntimeCacheBuilder Instance(IRuntimeFieldCacheStore store, IRecordRepository repo, int maxAttempts = 3, IReadOnlyList<AppField>? tableFields = null)
    {
        var (relational, formulas) = Projectors();
        var tables = Substitute.For<IAppTableRepository>();
        tables.GetByIdAsync(TableId, Arg.Any<CancellationToken>()).Returns(Table);
        var fields = Substitute.For<IAppFieldRepository>();
        fields.ListByTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(tableFields ?? Fields);
        var materialized = Substitute.For<IMaterializedFieldState>();
        materialized.RuntimeFieldIdsAsync(Arg.Any<CancellationToken>()).Returns(new HashSet<long>());
        var query = Substitute.For<IQueryContext>();
        query.UserId.Returns(9L);
        query.TenantId.Returns(17L);
        return new RuntimeCacheBuilder(tables, fields, Substitute.For<IReportRepository>(), repo, relational, formulas, materialized, store,
            Options.Create(new RuntimeCacheOptions { Enabled = true, BatchSize = 100, MaxRangeAttempts = maxAttempts, RangeLeaseMinutes = 3 }),
            NullLogger<RuntimeCacheBuilder>.Instance, null, null, Options.Create(new ReportSummaryOptions { ParallelWorkers = 1, RangeIds = 100 }), query, null);
    }

    private static async Task<RuntimeBuildRange?> Take(IRuntimeFieldCacheStore store) =>
        await store.ClaimRangeAsync("another-instance", TimeSpan.FromMinutes(3), 3, null, default);

    [Fact]
    public async Task TwoInstances_ShareOneBuild_EveryRecordIsWorkedOutOnce_AndTheFieldEndsReady()
    {
        var ledger = new Ledger();
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);
        var readsA = 0;
        var readsB = 0;
        var starter = Instance(store, Repo(() => Interlocked.Increment(ref readsA), delayMs: 40));
        var helper = Instance(store, Repo(() => Interlocked.Increment(ref readsB), delayMs: 40));

        var build = starter.BuildFieldAsync(Table, Fields, Formula, cacheKey: 0);
        var help = Task.Run(async () =>
        {
            // The second instance never saw the request: it finds the ranges in the database.
            while (ledger.Rows.Count == 0) await Task.Delay(5);
            while (await Take(store) is { } range) await helper.HelpAsync(range);
        });
        (await build).Should().BeTrue();
        await help;

        ledger.Written.Keys.OrderBy(i => i).Should().Equal(Enumerable.Range(1, Count).Select(i => (long)i), "no record is worked out twice or missed");
        ledger.WriteCount.Should().Be(Count, "each record is written once");
        readsA.Should().BeGreaterThan(0);
        readsB.Should().BeGreaterThan(0, "the second instance took part");
        ledger.State.Should().Be(RuntimeCacheStatus.Ready);
        ledger.FinishedOk.Should().BeGreaterThan(0);
        ledger.FinishedFailed.Should().Be(0);
    }

    [Fact]
    public async Task TheBuildIsPlannedAsTheUserWhoStartedIt_InRangesOfIds()
    {
        var ledger = new Ledger();
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);

        await Instance(store, Repo(() => { })).BuildFieldAsync(Table, Fields, Formula, cacheKey: 0);

        await store.Received(1).PlanRangesAsync(0, TableId, Fid, 9, Arg.Is<IReadOnlyList<(long After, long UpTo)>>(r => r.Count == 5 && r[0].After == 0 && r[0].UpTo == 100 && r[4].After == 400 && r[4].UpTo == long.MaxValue),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARangeThatFails_IsTriedAgain_AndTheFieldStillEndsReady()
    {
        var ledger = new Ledger();
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);
        var firstTry = 1;
        var repo = Repo(() => { }, failsFor: upTo => upTo == 300 && Interlocked.Exchange(ref firstTry, 0) == 1);

        (await Instance(store, repo).BuildFieldAsync(Table, Fields, Formula, 0)).Should().BeTrue();

        ledger.Written.Keys.OrderBy(i => i).Should().Equal(Enumerable.Range(1, Count).Select(i => (long)i));
        ledger.Rows.Single(r => r.After == 200).Attempts.Should().Be(2);
        ledger.State.Should().Be(RuntimeCacheStatus.Ready);
    }

    [Fact]
    public async Task ARangeThatKeepsFailing_FailsTheField_AfterTheAttemptsAreUsed()
    {
        var ledger = new Ledger();
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);
        var repo = Repo(() => { }, failsFor: upTo => upTo == 300);

        (await Instance(store, repo, maxAttempts: 3).BuildFieldAsync(Table, Fields, Formula, 0)).Should().BeFalse();

        ledger.Rows.Single(r => r.After == 200).Attempts.Should().Be(3);
        ledger.State.Should().Be(RuntimeCacheStatus.Failed);
        ledger.FinishedOk.Should().Be(0);
        await store.Received().FinishAsync(0, TableId, Fid, false, Arg.Is<string?>(e => e != null && e.Contains("boom")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARangeWhoseLeaseRanOut_IsTakenOverByTheInstanceThatStartedTheBuild()
    {
        var ledger = new Ledger
        {
            // Another instance took the third range and was killed: its lease has run out, one try was used.
            AfterPlan = rows => { rows[2].Status = 1; rows[2].Expired = true; rows[2].Attempts = 1; }
        };
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);

        (await Instance(store, Repo(() => { })).BuildFieldAsync(Table, Fields, Formula, 0)).Should().BeTrue();

        ledger.Written.Keys.OrderBy(i => i).Should().Equal(Enumerable.Range(1, Count).Select(i => (long)i));
        ledger.Rows[2].Attempts.Should().Be(2);
        ledger.State.Should().Be(RuntimeCacheStatus.Ready);
    }

    [Fact]
    public async Task TheInstanceThatStartedTheBuildCanDie_AnotherOneFinishesIt()
    {
        var ledger = new Ledger();
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);
        using var cancel = new CancellationTokenSource();
        var firstBatch = 0;
        // The starter is stopped (scaled in) while it works on its second range.
        var starterRepo = Repo(() => { if (Interlocked.Increment(ref firstBatch) == 2) cancel.Cancel(); }, delayMs: 20);

        var act = async () => await Instance(store, starterRepo).BuildFieldAsync(Table, Fields, Formula, 0, ct: cancel.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        ledger.State.Should().Be(RuntimeCacheStatus.Building, "the build is not over, only this instance stopped");

        // The range it held keeps its claim until the lease runs out; the helper takes everything else, then that one.
        var helper = Instance(store, Repo(() => { }));
        while (await Take(store) is { } range) await helper.HelpAsync(range);
        ledger.Rows.Where(r => r.Status == 1).ToList().ForEach(r => r.Expired = true);
        while (await Take(store) is { } range) await helper.HelpAsync(range);

        ledger.State.Should().Be(RuntimeCacheStatus.Ready, "whoever completes the last range marks the field Ready");
        ledger.Rows.Should().OnlyContain(r => r.Status == 2);
    }

    [Fact]
    public async Task WithoutTheLedgerTable_TheBuildIsWorkedOutInOneProcess_AsBefore()
    {
        var ledger = new Ledger { PlanWorks = false };
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);

        (await Instance(store, Repo(() => { })).BuildFieldAsync(Table, Fields, Formula, 0)).Should().BeTrue();

        ledger.Written.Keys.OrderBy(i => i).Should().Equal(Enumerable.Range(1, Count).Select(i => (long)i));
        await store.DidNotReceiveWithAnyArgs().ClaimRangeAsync(default!, default, default, default, default);
        await store.Received(1).FinishAsync(0, TableId, Fid, true, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenTheStoreDoesNotShareRanges_TheBuildIsWorkedOutInOneProcess_AsBefore()
    {
        var ledger = new Ledger();
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);
        store.SharesRanges.Returns(false);

        (await Instance(store, Repo(() => { })).BuildFieldAsync(Table, Fields, Formula, 0)).Should().BeTrue();

        await store.DidNotReceiveWithAnyArgs().PlanRangesAsync(default, default, default, default, default!, default);
        ledger.Written.Keys.Should().HaveCount(Count);
    }

    [Fact]
    public async Task HelpingWithAFieldThatIsGone_FailsTheBuild_InsteadOfLeavingItHanging()
    {
        var ledger = new Ledger();
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        ledger.Wire(store);
        await store.PlanRangesAsync(0, TableId, Fid, 9, [(0L, 100L)], default);
        var first = (await Take(store))!;
        var helper = Instance(store, Repo(() => { }), maxAttempts: 1, tableFields: [Source]);   // the table no longer has field 14

        await helper.HelpAsync(first);

        ledger.State.Should().Be(RuntimeCacheStatus.Failed);
        ledger.FinishedFailed.Should().Be(1);
    }

    // ── Workers that take their next piece of work from a shared ledger ────────────────────────────

    private static IReportWorkerFactory Factory(Action? created = null)
    {
        var factory = Substitute.For<IReportWorkerFactory>();
        factory.Create().Returns(_ =>
        {
            created?.Invoke();
            return new SummaryWorker(Substitute.For<IRecordRepository>(), Substitute.For<IRelationalProjector>(), Substitute.For<IFormulaProjector>());
        });
        return factory;
    }

    private sealed class Item(int id) { public int Id { get; } = id; }

    [Fact]
    public async Task RunClaimed_WorkersShareTheItems_EachIsProcessedOnce()
    {
        var queue = new ConcurrentQueue<Item>(Enumerable.Range(1, 20).Select(i => new Item(i)));
        var seen = new ConcurrentBag<int>();
        var running = 0;
        var peak = 0;

        await RangeWorkers.RunClaimedAsync<Item>(Factory(), workers: 4, auto: false, monitor: null, tenantId: 1,
            claim: _ => Task.FromResult(queue.TryDequeue(out var item) ? item : null),
            process: async (_, item, _) =>
            {
                var now = Interlocked.Increment(ref running);
                int seenPeak;
                while (now > (seenPeak = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seenPeak) != seenPeak) { }
                await Task.Delay(20);
                seen.Add(item.Id);
                Interlocked.Decrement(ref running);
            },
            onActive: null, ct: default);

        seen.OrderBy(i => i).Should().Equal(Enumerable.Range(1, 20));
        peak.Should().BeGreaterThan(1, "several workers worked at the same time");
    }

    [Fact]
    public async Task RunClaimed_InAutomaticMode_WorkersHeldBackByTheMonitor_StillEndWhenTheLedgerIsDrained()
    {
        var queue = new ConcurrentQueue<Item>(Enumerable.Range(1, 6).Select(i => new Item(i)));
        var processed = 0;
        var monitor = Substitute.For<ISummaryResourceMonitor>();
        monitor.AllowedWorkers(default, default).ReturnsForAnyArgs(1);   // the load allows one worker only

        var run = RangeWorkers.RunClaimedAsync<Item>(Factory(), workers: 4, auto: true, monitor, tenantId: 1,
            claim: _ => Task.FromResult(queue.TryDequeue(out var item) ? item : null),
            process: (_, _, _) => { Interlocked.Increment(ref processed); return Task.CompletedTask; },
            onActive: null, ct: default);

        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(run, "held-back workers must not wait for ever");
        await run;
        processed.Should().Be(6);
    }

    [Fact]
    public void ThePlanOfWorkers_FollowsTheSummarySettings()
    {
        var factory = Factory();

        RangeWorkers.Plan(new ReportSummaryOptions { ParallelWorkers = 0, MaxAutoWorkers = 8 }, factory).Should().Be((8, true));
        RangeWorkers.Plan(new ReportSummaryOptions { ParallelWorkers = 3 }, factory).Should().Be((3, false));
        RangeWorkers.Plan(new ReportSummaryOptions { ParallelWorkers = 1 }, factory).Should().Be((1, false));
        RangeWorkers.Plan(new ReportSummaryOptions { ParallelWorkers = 0 }, null).Should().Be((1, false), "no worker factory: sequential");
    }

    [Fact]
    public void TheSharedBuildSettings_AreOnByDefault()
    {
        var options = new RuntimeCacheOptions();

        options.ShareRanges.Should().BeTrue();
        options.RangeLeaseMinutes.Should().Be(3);
        options.MaxRangeAttempts.Should().Be(3);
        new RuntimeBuildProgress(0, 0, 5, 0, 450, null, RuntimeCacheStatus.Building).AllDone.Should().BeTrue();
        new RuntimeBuildProgress(0, 1, 4, 0, 400, null, RuntimeCacheStatus.Building).AllDone.Should().BeFalse();
        new RuntimeBuildProgress(0, 0, 0, 0, 0, null, null).AllDone.Should().BeFalse("no ranges is not a finished build");
    }
}
