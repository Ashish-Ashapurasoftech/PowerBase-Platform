using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.Domain.Exceptions;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>REST error mappings measured on the live realm (2026-12-04).</summary>
public class QbParity1204ErrorTests
{
    private static (int?, QbErrorBody) Map(Exception e)
    {
        var r = QbErrorBody.FromException(e);
        return (r.StatusCode, (QbErrorBody)r.Value!);
    }

    [Theory]
    [InlineData("App")]
    [InlineData("AppTable")]
    public void UnknownAppOrTable_IsUserTokenInvalid(string resource)
    {
        var (status, body) = Map(new NotFoundException(resource, Guid.Empty));
        status.Should().Be(401);
        (body.Message, body.Description).Should().Be(("Access denied", "User token is invalid"));
    }

    [Fact]
    public void OtherNotFound_StaysItemNotFound() =>
        Map(new NotFoundException("Report", 5)).Item1.Should().Be(404);

    [Fact]
    public void TokenNotAssignedToApp_IsUserTokenInvalid()
    {
        var (status, body) = Map(new UnauthorizedActionException("This user token does not have access to this application."));
        status.Should().Be(401);
        body.Description.Should().Be("User token is invalid");
    }

    [Fact]
    public void OtherForbidden_Stays403() =>
        Map(new UnauthorizedActionException("Only an application manager can delete file revisions.")).Item1.Should().Be(403);

    [Fact]
    public void UnknownDbid_IsQuickbase401()
    {
        var e = QbIdResolver.UnknownDbid();
        (e.StatusCode, e.Message, e.Description).Should().Be((401, "Access denied", "User token is invalid"));
    }
}
