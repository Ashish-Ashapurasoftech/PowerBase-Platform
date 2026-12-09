using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using FluentAssertions;
using PowerBase.API.Workers;
using Xunit;

namespace PowerBase.UnitTests.Search;

/// <summary>
/// The search worker renews the locks of the batch it is working on. A message that is already settled (completed, dead-lettered, sent
/// back to the queue) must be left out: renewing it always fails and the Service Bus client logs a warning for every failure.
/// </summary>
public class SearchLockRenewalTests
{
    private static ServiceBusReceivedMessage Message(string id) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("{}"), messageId: id, lockTokenGuid: Guid.NewGuid());

    // ---- the settled set

    [Fact]
    public void SettledMessages_AMarkedMessage_IsSettledAndOthersAreNot()
    {
        var a = Message("a");
        var b = Message("b");
        var settled = new SettledMessages();

        settled.Mark(a);

        settled.IsSettled(a).Should().BeTrue();
        settled.IsSettled(b).Should().BeFalse();
    }

    [Fact]
    public void SettledMessages_TheSameMessageDeliveredAgain_IsNotMistakenForTheSettledOne()
    {
        // A redelivery has the same message id and a new lock token: it needs its lock renewed like any other.
        var first = Message("same-id");
        var redelivered = Message("same-id");
        var settled = new SettledMessages();

        settled.Mark(first);

        settled.IsSettled(redelivered).Should().BeFalse();
    }

    [Fact]
    public void SettledMessages_Forget_RemovesOnlyTheGivenMessages()
    {
        var a = Message("a");
        var b = Message("b");
        var c = Message("c");
        var settled = new SettledMessages();
        settled.Mark(a);
        settled.Mark(b);
        settled.Mark(c);

        settled.Forget(new[] { a, b });

        settled.Count.Should().Be(1);
        settled.IsSettled(c).Should().BeTrue();
    }

    // ---- the renewal loop

    [Fact]
    public async Task KeepLocks_EveryMessageAlreadySettled_ReturnsAtOnceAndRenewsNothing()
    {
        var a = Message("a");
        var b = Message("b");
        var settled = new SettledMessages();
        settled.Mark(a);
        settled.Mark(b);
        var renewals = 0;

        var task = SearchIndexerWorker.KeepLocksAsync(new[] { a, b }, settled,
            (_, _) => { Interlocked.Increment(ref renewals); return Task.CompletedTask; }, CancellationToken.None);

        (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(task);
        renewals.Should().Be(0);
    }

    [Fact]
    public async Task KeepLocks_AMessageSettledWhileTheLoopWaits_IsNeverRenewed_TheOtherOneIs()
    {
        var a = Message("a");
        var b = Message("b");
        var settled = new SettledMessages();
        var renewed = new ConcurrentQueue<string>();
        var bRenewed = new TaskCompletionSource();
        using var stop = new CancellationTokenSource();

        // Neither message has a lock time, so both are due as soon as the first wait (about a second) is over.
        var task = SearchIndexerWorker.KeepLocksAsync(new[] { a, b }, settled, (m, _) =>
        {
            renewed.Enqueue(m.MessageId);
            if (m.MessageId == "b") bRenewed.TrySetResult();
            return Task.CompletedTask;
        }, stop.Token);

        settled.Mark(a); // while the loop is waiting

        (await Task.WhenAny(bRenewed.Task, Task.Delay(TimeSpan.FromSeconds(15)))).Should().BeSameAs(bRenewed.Task);
        stop.Cancel();
        try { await task; } catch (OperationCanceledException) { }

        renewed.Should().Contain("b");
        renewed.Should().NotContain("a");
    }

    [Fact]
    public async Task KeepLocks_ARenewalThatFails_DropsThatMessageAndEndsWhenNoneIsLeft()
    {
        var a = Message("a");
        var calls = new ConcurrentQueue<string>();

        var task = SearchIndexerWorker.KeepLocksAsync(new[] { a }, new SettledMessages(), (m, _) =>
        {
            calls.Enqueue(m.MessageId);
            throw new ServiceBusException("lock lost", ServiceBusFailureReason.MessageLockLost);
        }, CancellationToken.None);

        (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(15)))).Should().BeSameAs(task);
        calls.Should().ContainSingle("a message whose lock is gone is tried once and then left alone");
    }
}
