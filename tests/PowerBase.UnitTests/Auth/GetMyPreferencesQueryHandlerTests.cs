using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Auth.Queries.GetMyPreferences;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Auth;

public class GetMyPreferencesQueryHandlerTests
{
    private readonly IUserRepository _userRepo = Substitute.For<IUserRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();

    private GetMyPreferencesQueryHandler CreateSut() => new(_userRepo, _queryContext);

    [Fact]
    public async Task HandleAsync_AuthenticatedUser_ReturnsTheirPreferencesJson()
    {
        _queryContext.UserId.Returns(5L);
        _userRepo.GetPreferencesJsonAsync(5L).Returns("{\"theme\":\"abyss\"}");
        var sut = CreateSut();

        var result = await sut.HandleAsync(new GetMyPreferencesQuery());

        result.Should().Be("{\"theme\":\"abyss\"}");
    }

    [Fact]
    public async Task HandleAsync_NeverSaved_ReturnsNull()
    {
        _queryContext.UserId.Returns(5L);
        _userRepo.GetPreferencesJsonAsync(5L).Returns((string?)null);
        var sut = CreateSut();

        (await sut.HandleAsync(new GetMyPreferencesQuery())).Should().BeNull();
    }

    [Fact]
    public async Task HandleAsync_ReadsOnlyThePreferencesColumn_NotTheWholeUserRow()
    {
        _queryContext.UserId.Returns(5L);
        var sut = CreateSut();

        await sut.HandleAsync(new GetMyPreferencesQuery());

        await _userRepo.DidNotReceiveWithAnyArgs().GetByIdAsync(default);
    }

    [Fact]
    public async Task HandleAsync_UnauthenticatedUser_ThrowsUnauthorizedActionException()
    {
        _queryContext.UserId.Returns(0L);
        var sut = CreateSut();

        await sut.Invoking(s => s.HandleAsync(new GetMyPreferencesQuery()))
            .Should().ThrowAsync<UnauthorizedActionException>();
    }
}
