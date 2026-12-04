using FluentAssertions;
using PowerBase.Infrastructure.Repositories;
using Xunit;

namespace PowerBase.UnitTests.Records;

/// <summary>A Reference picker SEARCH on a big parent table (rows read in record-number order) asks SQL Server for a parallel plan:
/// with fewer than a page of matches it reads every row, and that scan is the whole cost. Nothing else gets the hint.</summary>
public class ReferenceSearchHintTests
{
    [Theory]
    [InlineData("acme")]
    [InlineData("2025")]
    [InlineData("  x  ")]
    public void SearchInRecordOrder_AsksForAParallelPlan(string search)
    {
        var hint = RecordRepository.ParallelSearchHint(readsInRecordOrder: true, search);

        hint.Should().Contain("USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')");
        hint.TrimStart().Should().StartWith("OPTION (", "it is a trailing query option, after the OFFSET / FETCH clause");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoSearch_GetsNoHint_TheFirstPageStopsEarlyOnItsOwn(string? search) =>
        RecordRepository.ParallelSearchHint(readsInRecordOrder: true, search).Should().BeEmpty();

    [Theory]
    [InlineData("acme")]
    [InlineData(null)]
    public void NotReadInRecordOrder_SmallTableOrReportSort_GetsNoHint(string? search) =>
        RecordRepository.ParallelSearchHint(readsInRecordOrder: false, search).Should().BeEmpty();
}
