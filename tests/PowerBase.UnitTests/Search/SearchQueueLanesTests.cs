using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PowerBase.API.Workers;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Search;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Search;

/// <summary>
/// The two search queues keep their meaning (single-record changes on the priority queue, bulk and heavy work on the standard one); these
/// cover how a batch of the standard queue is split by weight, the page size of heavy pages, and how the relay chooses a queue.
/// </summary>
public class SearchQueueLanesTests
{
    // ---- a received batch is split by weight

    private static bool Heavy(string item) => item.StartsWith('H');

    [Fact]
    public void Record_changes_are_all_kept_in_order_and_heavy_pages_stop_at_the_budget()
    {
        var plan = SearchBatchPlanner.Split(new[] { "L1", "H1", "L2", "H2", "H3", "L3", "H4" }, Heavy, heavyBudget: 2);

        plan.Light.Should().Equal("L1", "L2", "L3");
        plan.Heavy.Should().Equal("H1", "H2");
        plan.Deferred.Should().Equal("H3", "H4");
    }

    [Fact]
    public void A_budget_below_one_still_takes_one_heavy_page_so_the_queue_always_moves()
    {
        var plan = SearchBatchPlanner.Split(new[] { "H1", "H2" }, Heavy, heavyBudget: 0);

        plan.Heavy.Should().Equal("H1");
        plan.Deferred.Should().Equal("H2");
    }

    [Fact]
    public void A_batch_without_heavy_pages_defers_nothing()
    {
        var plan = SearchBatchPlanner.Split(new[] { "L1", "L2" }, Heavy, heavyBudget: 5);

        plan.Light.Should().HaveCount(2);
        plan.Heavy.Should().BeEmpty();
        plan.Deferred.Should().BeEmpty();
    }

    [Theory]
    [InlineData(IndexAction.Upsert, false)]
    [InlineData(IndexAction.Delete, false)]
    [InlineData(IndexAction.BackfillField, true)]
    [InlineData(IndexAction.NullifyField, true)]
    [InlineData(IndexAction.ReindexTable, true)]
    public void Only_field_job_and_table_move_pages_are_heavy(IndexAction action, bool heavy) =>
        SearchBatchPlanner.IsHeavy(action).Should().Be(heavy);

    // ---- page size of a field job / table move

    [Fact]
    public void Heavy_pages_default_to_a_hundred_records_and_the_admin_backfill_keeps_five_hundred()
    {
        SearchWideMigration.DefaultPageSize.Should().Be(100);
        SearchWideMigration.BackfillPageSize.Should().Be(500);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(100, 100)]
    [InlineData(500, 500)]
    [InlineData(5000, 500)]
    public void A_configured_page_size_is_kept_within_ten_and_five_hundred(int configured, int expected) =>
        SearchWideMigration.ClampPageSize(configured).Should().Be(expected);

    [Fact]
    public void A_message_with_a_cursor_uses_the_configured_page_size_and_one_that_pages_by_position_keeps_five_hundred()
    {
        SearchIndexerWorker.PageSizeFor(new SearchIndexMessage { Action = IndexAction.BackfillField, AfterId = 0 })
            .Should().Be(SearchWideMigration.PageSize);
        SearchIndexerWorker.PageSizeFor(new SearchIndexMessage { Action = IndexAction.ReindexTable, AfterId = null, Page = 3 })
            .Should().Be(SearchWideMigration.BackfillPageSize, "its position (page 3) only means the same records with the size it was queued with");
    }

    // ---- which queue the relay uses

    [Theory]
    [InlineData(0, 100, false)]
    [InlineData(1, 100, true)]
    [InlineData(100, 100, true)]
    [InlineData(101, 100, false)]
    [InlineData(5, 0, false)]
    public void A_small_relay_round_uses_the_priority_queue_and_a_big_one_the_standard_queue(int count, int max, bool priority) =>
        SearchOutboxPlanner.UsePriorityQueue(count, max).Should().Be(priority);

    private static SearchOutboxRelay Relay(IMessagePublisher publisher, ISearchOutbox outbox, out IServiceProvider services)
    {
        var collection = new ServiceCollection();
        collection.AddSingleton(publisher);
        collection.AddSingleton(outbox);
        collection.AddScoped<IQueryContext>(_ => Substitute.For<IQueryContext>());
        services = collection.BuildServiceProvider();
        return new SearchOutboxRelay(services, Substitute.For<IControlConnectionFactory>(),
            new ConfigurationBuilder().Build(), NullLogger<SearchOutboxRelay>.Instance);
    }

    private static IReadOnlyList<SearchOutboxEntry> Rows(int count) =>
        Enumerable.Range(1, count).Select(i => new SearchOutboxEntry(i, 7, 2, Guid.NewGuid(), IndexAction.Upsert, 100 + i, 1)).ToList();

    [Fact]
    public async Task The_relay_sends_a_small_round_to_the_priority_queue()
    {
        var publisher = Substitute.For<IMessagePublisher>();
        var outbox = Substitute.For<ISearchOutbox>();
        outbox.ClaimDueAsync(default, default, default, default, default).ReturnsForAnyArgs(Rows(30));
        var relay = Relay(publisher, outbox, out _);

        await relay.RelayTenantAsync(5, CancellationToken.None);

        await publisher.Received(1).PublishPriorityBatchAsync(Arg.Is<IEnumerable<SearchIndexMessage>>(m => m.Count() == 30), Arg.Any<CancellationToken>());
        await publisher.DidNotReceiveWithAnyArgs().PublishBatchAsync<SearchIndexMessage>(default!, default);
    }

    [Fact]
    public async Task The_relay_sends_a_big_round_to_the_standard_queue()
    {
        var publisher = Substitute.For<IMessagePublisher>();
        var outbox = Substitute.For<ISearchOutbox>();
        outbox.ClaimDueAsync(default, default, default, default, default).ReturnsForAnyArgs(Rows(250));
        var relay = Relay(publisher, outbox, out _);

        await relay.RelayTenantAsync(5, CancellationToken.None);

        await publisher.Received(1).PublishBatchAsync(Arg.Is<IEnumerable<SearchIndexMessage>>(m => m.Count() == 250), Arg.Any<CancellationToken>());
        await publisher.DidNotReceiveWithAnyArgs().PublishPriorityBatchAsync<SearchIndexMessage>(default!, default);
    }

    [Fact]
    public void The_relay_does_not_send_from_a_process_without_a_service_bus_connection()
    {
        var publisher = Substitute.For<IMessagePublisher>();
        publisher.IsConfigured.Returns(false);
        var relay = Relay(publisher, Substitute.For<ISearchOutbox>(), out _);

        relay.CanSend().Should().BeFalse("claiming a row counts an attempt, and nothing would be sent");
    }

    [Fact]
    public void The_relay_sends_from_a_process_with_a_service_bus_connection()
    {
        var publisher = Substitute.For<IMessagePublisher>();
        publisher.IsConfigured.Returns(true);
        var relay = Relay(publisher, Substitute.For<ISearchOutbox>(), out _);

        relay.CanSend().Should().BeTrue();
    }

    [Fact]
    public void The_publisher_says_whether_a_service_bus_connection_is_configured()
    {
        new ServiceBusPublisher(new ConfigurationBuilder().Build()).IsConfigured.Should().BeFalse();
        new ServiceBusPublisher(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureServiceBus:ConnectionString"] = "Endpoint=sb://example.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA=="
        }).Build()).IsConfigured.Should().BeTrue();
    }
}
