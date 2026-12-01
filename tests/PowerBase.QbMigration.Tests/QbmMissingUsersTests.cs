using FluentAssertions;
using PowerBase.Infrastructure.QbMigration;

namespace PowerBase.QbMigration.Tests;

public class QbmMissingUsersTests
{
    [Theory]
    [InlineData("Mendy Fried", "x@y.com", "Mendy Fried", "Mendy", "Fried")]
    [InlineData("  Anna Maria  Lopez ", "x@y.com", "Anna Maria  Lopez", "Anna", "Maria  Lopez")]
    [InlineData("support", "support@y.com", "support", "support", null)]
    [InlineData(null, "former.staff@y.com", "former.staff", "former.staff", null)]
    [InlineData("  ", "a@y.com", "a", "a", null)]
    public void QuickBase_names_become_account_names(string? qbName, string email, string name, string first, string? last) =>
        QbmMissingUsers.SplitName(qbName, email).Should().Be((name, first, last));
}
