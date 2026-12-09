using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PowerBase.API.Workers;
using PowerBase.Application.RuntimeCache;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>The runtime cache queue: a report's own fields have a priority channel of their own, and a job counts as running until it is done.</summary>
public class RuntimeCacheQueueTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly RuntimeCacheJob AppJob = new(17, 9, 1);
    private static readonly RuntimeCacheJob ReportJob = new(17, 9, 1, ReportId: 5);

    private static async Task<RuntimeCacheJob> FirstOf(IAsyncEnumerable<RuntimeCacheJob> jobs)
    {
        using var cts = new CancellationTokenSource(Wait);
        await foreach (var job in jobs.WithCancellation(cts.Token)) return job;
        throw new InvalidOperationException("no job");
    }

    [Fact]
    public async Task AReportsJobIsReadByThePriorityLoop_NotByTheAppLoop()
    {
        var queue = new RuntimeCacheQueue();
        queue.Enqueue(AppJob);
        queue.Enqueue(ReportJob);

        (await FirstOf(queue.ReadPriorityAsync(CancellationToken.None))).Should().Be(ReportJob);
        (await FirstOf(queue.ReadAllAsync(CancellationToken.None))).Should().Be(AppJob);
    }

    [Fact]
    public async Task AJobIsRunningFromTheMomentItIsTaken_UntilTheWorkerIsDoneWithIt()
    {
        var queue = new RuntimeCacheQueue();
        queue.Enqueue(ReportJob);
        queue.IsRunning(ReportJob).Should().BeFalse("it is only queued");

        await FirstOf(queue.ReadPriorityAsync(CancellationToken.None));
        queue.IsRunning(ReportJob).Should().BeTrue();

        queue.Finished(ReportJob);
        queue.IsRunning(ReportJob).Should().BeFalse();
    }

    [Fact]
    public void TheSameJobIsQueuedOnlyOnceWhileItWaits_AndEachReportHasItsOwn()
    {
        var queue = new RuntimeCacheQueue();

        queue.Enqueue(ReportJob).Should().BeTrue();
        queue.Enqueue(ReportJob).Should().BeFalse();
        queue.Enqueue(ReportJob with { ReportId = 6 }).Should().BeTrue("another report is another job");
        queue.Enqueue(AppJob).Should().BeTrue("the app-wide job is separate from a report's");
        queue.LastQueuedUtc(ReportJob).Should().NotBeNull();
    }
}
