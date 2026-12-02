using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;

namespace PowerBase.UnitTests.Records;

/// <summary>The query guard's row estimate: catalog counts, cached for a minute, and unknown (null = allow) on any failure.</summary>
public class TableRowEstimatorTests
{
    private readonly ITenantConnectionFactory _connections = Substitute.For<ITenantConnectionFactory>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public TableRowEstimatorTests() => _queryContext.TenantId.Returns(11L);

    [Fact]
    public async Task A_failure_is_unknown_not_an_error_and_is_remembered_so_the_database_is_not_asked_again()
    {
        _connections.CreateAsync(Arg.Any<CancellationToken>()).Returns<SqlConnection>(_ => throw new InvalidOperationException("no connection"));
        var sut = new TableRowEstimator(_connections, _queryContext, _cache);

        (await sut.EstimateRowsAsync(5)).Should().BeNull();
        (await sut.EstimateRowsAsync(5)).Should().BeNull();

        await _connections.Received(1).CreateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_cancelled_request_is_not_turned_into_unknown()
    {
        _connections.CreateAsync(Arg.Any<CancellationToken>()).Returns<SqlConnection>(_ => throw new OperationCanceledException());
        var sut = new TableRowEstimator(_connections, _queryContext, _cache);

        await sut.Invoking(s => s.EstimateRowsAsync(5)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Each_table_and_tenant_has_its_own_cache_entry()
    {
        _connections.CreateAsync(Arg.Any<CancellationToken>()).Returns<SqlConnection>(_ => throw new InvalidOperationException());
        var sut = new TableRowEstimator(_connections, _queryContext, _cache);

        await sut.EstimateRowsAsync(5);
        await sut.EstimateRowsAsync(6);

        await _connections.Received(2).CreateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void The_estimate_reads_the_partition_catalog_without_scanning_the_table()
    {
        TableRowEstimator.EstimateSql.Should().Contain("sys.partitions").And.Contain("index_id IN (0, 1)").And.NotContain("COUNT(");
        TableRowEstimator.CacheFor.Should().Be(TimeSpan.FromSeconds(60));
    }
}
