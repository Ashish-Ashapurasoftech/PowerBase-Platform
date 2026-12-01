using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.RuntimeCache;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>P8 of PLAN_Runtime_Field_Cache.md: a user's own cache goes at logout / session expiry, never while another session is live.</summary>
public class RuntimeCacheCleanupTests
{
    private readonly IAuditRepository _audit = Substitute.For<IAuditRepository>();
    private readonly IRuntimeFieldCacheStore _store = Substitute.For<IRuntimeFieldCacheStore>();

    [Fact]
    public async Task RemovesOnlyUsersWithNoLiveSession()
    {
        _audit.UsersWithLiveSessionsAsync(17, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(new HashSet<long> { 2 });

        var removed = await RuntimeCacheCleanup.RemoveUsersWithoutSessionsAsync(17, [1, 2, 3, 3], _audit, _store);

        removed.Should().Be(2);
        await _store.Received(1).DeleteUserAsync(1, Arg.Any<CancellationToken>());
        await _store.Received(1).DeleteUserAsync(3, Arg.Any<CancellationToken>());
        await _store.DidNotReceive().DeleteUserAsync(2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NeverTouchesTheSharedCache()
    {
        (await RuntimeCacheCleanup.RemoveUsersWithoutSessionsAsync(17, [0], _audit, _store)).Should().Be(0);

        await _store.DidNotReceive().DeleteUserAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().UsersWithLiveSessionsAsync(Arg.Any<long>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

}
