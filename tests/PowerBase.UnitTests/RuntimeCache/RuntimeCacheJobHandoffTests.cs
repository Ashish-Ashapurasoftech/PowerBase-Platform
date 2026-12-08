using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.API.Workers;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>RuntimeCache:Where = Compute: the API writes a job, a ComputeWorker replica claims it, runs it and removes it.</summary>
public class RuntimeCacheJobHandoffTests
{
    private static readonly RuntimeCacheJob Job = new(17, 9, 1, 5);

    // ── the ComputeWorker's side: one claimed job ─────────────────────────────────────────────────

    private static RuntimeCacheJobExecutor Executor(IRuntimeFieldCacheStore store, IAppTableRepository tables, TimeSpan? beat = null)
    {
        var builder = new RuntimeCacheBuilder(tables, Substitute.For<IAppFieldRepository>(), Substitute.For<IReportRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IRelationalProjector>(), Substitute.For<IFormulaProjector>(), Substitute.For<IMaterializedFieldState>(), store,
            Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheBuilder>.Instance);
        return new RuntimeCacheJobExecutor(builder, store, Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheJobExecutor>.Instance, beat);
    }

    [Fact]
    public async Task AJobThatRuns_IsRemovedWhenItIsDone()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        var tables = Substitute.For<IAppTableRepository>();
        tables.ListByAppAsync(1, Arg.Any<CancellationToken>()).Returns(new List<AppTable>());   // nothing to build: the job is done at once

        await Executor(store, tables).RunAsync(Job);

        await store.Received(1).CompleteJobAsync(Job, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AJobThatFails_IsLoggedAndRemoved_SoTheNextAppOpenWritesItAgain()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        var tables = Substitute.For<IAppTableRepository>();
        tables.ListByAppAsync(1, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<AppTable>>(_ => throw new InvalidOperationException("boom"));

        await Executor(store, tables).RunAsync(Job);

        await store.Received(1).CompleteJobAsync(Job, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AJobStoppedByAShutdown_StaysForAnotherReplica()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        using var cancel = new CancellationTokenSource();
        var tables = Substitute.For<IAppTableRepository>();
        tables.ListByAppAsync(1, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<AppTable>>(_ =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });

        var act = async () => await Executor(store, tables).RunAsync(Job, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await store.DidNotReceiveWithAnyArgs().CompleteJobAsync(default!, default);
    }

    [Fact]
    public async Task WhileAJobRuns_ItsLeaseIsRenewed_SoAReplicaThatDiesOnlyDelaysIt()
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        var tables = Substitute.For<IAppTableRepository>();
        tables.ListByAppAsync(1, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await Task.Delay(300);   // a long build
            return (IReadOnlyList<AppTable>)new List<AppTable>();
        });

        await Executor(store, tables, beat: TimeSpan.FromMilliseconds(40)).RunAsync(Job);

        await store.Received().RenewJobAsync(Job, RuntimeCacheBuilder.Owner, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    // ── the API's side: write the job, follow it ─────────────────────────────────────────────────

    private static (RuntimeCacheJobForwarder Forwarder, IRuntimeFieldCacheStore Store, RuntimeCacheQueue Queue) Forwarder(RuntimeCacheOptions? options = null)
    {
        var store = Substitute.For<IRuntimeFieldCacheStore>();
        store.EnqueueJobAsync(default!, default).ReturnsForAnyArgs(true);
        var services = new ServiceCollection()
            .AddScoped<QueryContext>()
            .AddScoped<IQueryContext>(sp => sp.GetRequiredService<QueryContext>())
            .AddScoped(_ => store)
            .BuildServiceProvider();
        var queue = new RuntimeCacheQueue();
        var forwarder = new RuntimeCacheJobForwarder(queue, services, Options.Create(options ?? new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheJobForwarder>.Instance)
        {
            PollEvery = TimeSpan.FromMilliseconds(20)
        };
        return (forwarder, store, queue);
    }

    [Fact]
    public async Task TheApiWritesTheJob_AndFollowsItUntilItIsGone()
    {
        var (forwarder, store, _) = Forwarder();
        var states = new Queue<RuntimeJobState>([
            new(RuntimeJobStatus.Queued, DateTime.UtcNow), new(RuntimeJobStatus.Running, DateTime.UtcNow), new(RuntimeJobStatus.Running, DateTime.UtcNow),
            new(RuntimeJobStatus.None, null)]);
        store.JobStateAsync(default!, default).ReturnsForAnyArgs(_ => Task.FromResult(states.Count > 1 ? states.Dequeue() : states.Peek()));

        await forwarder.ForwardAsync(Job, default);

        await store.Received(1).EnqueueJobAsync(Job, Arg.Any<CancellationToken>());
        states.Peek().Status.Should().Be(RuntimeJobStatus.None, "it followed the job to its end");
    }

    [Fact]
    public async Task AJobNobodyClaims_StopsHoldingTheReport_AfterTheUnclaimedTime()
    {
        var (forwarder, store, _) = Forwarder(new RuntimeCacheOptions { Enabled = true, JobUnclaimedMinutes = 2 });
        store.JobStateAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(new RuntimeJobState(RuntimeJobStatus.Queued, DateTime.UtcNow.AddMinutes(-3))));

        await forwarder.ForwardAsync(Job, default).WaitAsync(TimeSpan.FromSeconds(5));   // ends: it does not wait for ever for a ComputeWorker that is not there

        await store.Received(1).JobStateAsync(Job, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithoutTheJobTable_TheApiGivesUpAtOnce_AndDoesNotPoll()
    {
        var (forwarder, store, _) = Forwarder();
        store.EnqueueJobAsync(default!, default).ReturnsForAnyArgs(false);

        await forwarder.ForwardAsync(Job, default);

        await store.DidNotReceiveWithAnyArgs().JobStateAsync(default!, default);
    }

    [Fact]
    public void TheCacheIsBuiltInTheApi_UnlessTheSettingSaysCompute()
    {
        new RuntimeCacheOptions().BuildsInCompute.Should().BeFalse("the default is the old behaviour: nothing changes until the ComputeWorker is set up");
        new RuntimeCacheOptions { Where = "Compute" }.BuildsInCompute.Should().BeTrue();
        new RuntimeCacheOptions { Where = "compute" }.BuildsInCompute.Should().BeTrue();
        new RuntimeCacheOptions { Where = "Api" }.BuildsInCompute.Should().BeFalse();
    }
}
