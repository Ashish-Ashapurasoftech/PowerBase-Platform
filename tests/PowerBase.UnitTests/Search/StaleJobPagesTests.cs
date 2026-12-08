using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using FluentAssertions;
using PowerBase.API.Workers;
using PowerBase.Application.Common.Models;
using Xunit;

namespace PowerBase.UnitTests.Search;

/// <summary>
/// The relay re-sends a field job that has not moved for a while, and in a backlog the original is still queued, so the same page runs
/// twice. A page whose job is gone, or no longer at the page's start, is dropped before it is read; so is a second copy of the same page
/// in one batch.
/// </summary>
public class StaleJobPagesTests
{
    private static SearchIndexMessage Page(long? jobId, long? afterId, IndexAction action = IndexAction.BackfillField, long tenantId = 17) => new()
    {
        Action = action,
        TenantId = tenantId,
        AppId = 1,
        TableId = 244,
        FieldId = 9,
        Page = 1,
        AfterId = afterId,
        JobId = jobId
    };

    private static ServiceBusReceivedMessage Message(SearchIndexMessage body) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString(JsonSerializer.Serialize(body)), messageId: Guid.NewGuid().ToString(), lockTokenGuid: Guid.NewGuid());

    private static (ServiceBusReceivedMessage Message, SearchIndexMessage Page) Pair(SearchIndexMessage page) => (Message(page), page);

    // ---- which messages are field-job pages

    [Theory]
    [InlineData(IndexAction.BackfillField)]
    [InlineData(IndexAction.NullifyField)]
    public void AsJobPage_AFieldJobPageThatNamesItsJob_IsReturned(IndexAction action)
    {
        var page = StaleJobPages.AsJobPage(Message(Page(5, 100, action)));

        page.Should().NotBeNull();
        page!.JobId.Should().Be(5);
        page.AfterId.Should().Be(100);
    }

    [Fact]
    public void AsJobPage_AFieldJobPageWithoutAJob_IsNotOneToCheck()
    {
        StaleJobPages.AsJobPage(Message(Page(null, 100))).Should().BeNull();
    }

    [Theory]
    [InlineData(IndexAction.Upsert)]
    [InlineData(IndexAction.Delete)]
    [InlineData(IndexAction.ReindexTable)]
    public void AsJobPage_AnyOtherAction_IsNotOneToCheck(IndexAction action)
    {
        StaleJobPages.AsJobPage(Message(Page(5, 100, action))).Should().BeNull();
    }

    [Fact]
    public void AsJobPage_ABodyThatIsNotJson_IsNotOneToCheck()
    {
        var garbage = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("not json"), lockTokenGuid: Guid.NewGuid());

        StaleJobPages.AsJobPage(garbage).Should().BeNull();
    }

    // ---- is the page still worth running

    [Fact]
    public void IsStale_TheJobIsStillAtThePagesStart_IsNotStale()
    {
        StaleJobPages.IsStale(Page(5, 100), new Dictionary<long, long> { [5] = 100 }).Should().BeFalse();
    }

    [Fact]
    public void IsStale_TheJobMovedOn_IsStale()
    {
        // another copy of the page did it and moved the job to the next page
        StaleJobPages.IsStale(Page(5, 100), new Dictionary<long, long> { [5] = 200 }).Should().BeTrue();
    }

    [Fact]
    public void IsStale_TheJobIsGone_IsStale()
    {
        // it ended, or a newer identical job replaced it
        StaleJobPages.IsStale(Page(5, 100), new Dictionary<long, long> { [6] = 100 }).Should().BeTrue();
        StaleJobPages.IsStale(Page(5, 100), new Dictionary<long, long>()).Should().BeTrue();
    }

    [Fact]
    public void IsStale_AMessageWithoutAPosition_StartsAtZero()
    {
        // the worker's compare-and-set uses 0 for it too
        StaleJobPages.IsStale(Page(5, null), new Dictionary<long, long> { [5] = 0 }).Should().BeFalse();
        StaleJobPages.IsStale(Page(5, null), new Dictionary<long, long> { [5] = 500 }).Should().BeTrue();
    }

    // ---- the batch

    [Fact]
    public void FindStale_OnlyThePagesAtTheirJobsPosition_AreKept()
    {
        var current = Pair(Page(5, 100));      // job 5 is at 100
        var old = Pair(Page(6, 100));          // job 6 has moved to 300
        var gone = Pair(Page(7, 100));         // job 7 is gone
        var positions = new Dictionary<long, long> { [5] = 100, [6] = 300 };

        var stale = StaleJobPages.FindStale([current, old, gone], positions);

        stale.Should().BeEquivalentTo(new[] { old.Message, gone.Message });
    }

    [Fact]
    public void FindStale_TheSamePageTwiceInOneBatch_KeepsTheFirstAndDropsTheCopy()
    {
        var first = Pair(Page(5, 100));
        var copy = Pair(Page(5, 100));
        var positions = new Dictionary<long, long> { [5] = 100 };

        var stale = StaleJobPages.FindStale([first, copy], positions);

        stale.Should().ContainSingle().Which.Should().BeSameAs(copy.Message);
    }

    [Fact]
    public void FindStale_TwoPagesOfOneJobThatAreNotTheSamePage_OnlyTheCurrentOneRuns()
    {
        // the job is at 200: the page from 100 was done, the page from 200 is next
        var done = Pair(Page(5, 100));
        var next = Pair(Page(5, 200));
        var positions = new Dictionary<long, long> { [5] = 200 };

        var stale = StaleJobPages.FindStale([done, next], positions);

        stale.Should().ContainSingle().Which.Should().BeSameAs(done.Message);
    }

    [Fact]
    public void FindStale_ThreeCopiesOfOnePage_KeepsOnlyTheFirst()
    {
        var positions = new Dictionary<long, long> { [5] = 100 };
        var first = Pair(Page(5, 100));
        var second = Pair(Page(5, 100));
        var third = Pair(Page(5, 100));

        var stale = StaleJobPages.FindStale([first, second, third], positions);

        stale.Should().HaveCount(2).And.NotContain(first.Message);
    }

    [Fact]
    public void FindStale_NothingStale_ReturnsEmpty()
    {
        var a = Pair(Page(1, 0));
        var b = Pair(Page(2, 500));

        StaleJobPages.FindStale([a, b], new Dictionary<long, long> { [1] = 0, [2] = 500 }).Should().BeEmpty();
    }
}
