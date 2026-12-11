using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Infrastructure;

/// <summary>The runner shared by the schema engine and Change Type. The lock/retry rule itself is covered by DdlRetryTests (a
/// SqlException cannot be built in a unit test); here: what passes through untouched.</summary>
public class DdlRunnerTests
{
    private static DdlRunner Runner() =>
        new(Substitute.For<ITenantConnectionFactory>(), new SchemaDdlOptions(), NullLogger.Instance);

    [Fact]
    public async Task RunDdlAsync_Success_ReturnsTheResultAfterOneAttempt()
    {
        var calls = 0;
        var result = await Runner().RunDdlAsync(244, "ChangeType.Convert", 46, () => { calls++; return Task.FromResult(7); }, CancellationToken.None);

        result.Should().Be(7);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task RunDdlAsync_NotALockError_IsThrownAsItIsWithoutRetry()
    {
        var calls = 0;
        var error = new InvalidOperationException("data couldn't be converted");
        var act = () => Runner().RunDdlAsync(244, "ChangeType.Convert", 46, () => { calls++; return Task.FromException<int>(error); }, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(error);
        calls.Should().Be(1);
    }

    [Fact]
    public void DdlLockName_IsTheLockTheComputeWorkerTakes() =>
        DdlRunner.DdlLockName(244).Should().Be("pb_ddl_t_244");
}
