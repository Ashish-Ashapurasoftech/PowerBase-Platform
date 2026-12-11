using System.Data.Common;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Records;

public class GhostFieldGuardTests
{
    private sealed class FakeDbException(string message) : DbException(message);

    private static AppField Field(int fid) => new() { Id = 1000 + fid, Fid = fid, TypeCode = "Text" };
    private readonly ILogger _logger = Substitute.For<ILogger>();

    [Fact]
    public void MissingFids_ReadsEveryMissingColumn_IncludingEndColumns()
    {
        var ex = new FakeDbException("Invalid column name 'f_46'.\nInvalid column name 'f_12_e'.");
        GhostFieldGuard.MissingFids(ex).Should().BeEquivalentTo([46, 12]);
    }

    [Fact]
    public void MissingFids_NotADatabaseError_Empty() =>
        GhostFieldGuard.MissingFids(new InvalidOperationException("Invalid column name 'f_46'.")).Should().BeEmpty();

    [Fact]
    public async Task ReadAsync_GhostField_ReadsAgainWithoutItAndLogsAnError()
    {
        var fields = new[] { Field(6), Field(46), Field(7) };
        var calls = new List<int[]>();

        var (result, used) = await GhostFieldGuard.ReadAsync<string>(fields, f =>
        {
            calls.Add(f.Select(x => x.Fid!.Value).ToArray());
            return f.Any(x => x.Fid == 46) ? throw new FakeDbException("Invalid column name 'f_46'.") : Task.FromResult("row");
        }, _logger, 244);

        result.Should().Be("row");
        used.Select(f => f.Fid).Should().Equal(6, 7);
        calls.Should().HaveCount(2);
        _logger.ReceivedWithAnyArgs(1).Log(LogLevel.Error, default, default(object)!, default, default!);
    }

    [Fact]
    public async Task ReadAsync_OtherDatabaseError_IsRethrownWithoutRetry()
    {
        var calls = 0;
        var act = () => GhostFieldGuard.ReadAsync<string>([Field(6)], _ => { calls++; throw new FakeDbException("Deadlock victim"); }, _logger, 1);

        await act.Should().ThrowAsync<FakeDbException>();
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ReadAsync_MissingColumnNotAmongTheFields_IsRethrown()
    {
        var calls = 0;
        var act = () => GhostFieldGuard.ReadAsync<string>([Field(6)], _ => { calls++; throw new FakeDbException("Invalid column name 'f_99'."); }, _logger, 1);

        await act.Should().ThrowAsync<FakeDbException>();
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ReadAsync_StillFailingAfterTheRetry_Throws()
    {
        var act = () => GhostFieldGuard.ReadAsync<string>([Field(6), Field(46)],
            _ => throw new FakeDbException("Invalid column name 'f_46'."), _logger, 1);

        await act.Should().ThrowAsync<FakeDbException>();
    }
}
