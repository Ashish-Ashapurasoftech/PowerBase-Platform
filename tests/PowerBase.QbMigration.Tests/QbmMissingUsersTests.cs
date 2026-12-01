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

    [Fact]
    public void Long_QuickBase_names_fit_the_user_columns()
    {
        var (name, first, last) = QbmMissingUsers.SplitName(new string('a', 150) + " " + new string('b', 150), "x@y.com");
        name.Length.Should().Be(200);
        first!.Length.Should().Be(100);
        last!.Length.Should().BeLessThanOrEqualTo(100);

        var (single, onlyFirst, none) = QbmMissingUsers.SplitName(new string('c', 300), "x@y.com");
        single.Length.Should().Be(200);
        onlyFirst!.Length.Should().Be(100);
        none.Should().BeNull();
    }

    [Theory]
    [InlineData("short", 10, "short")]
    [InlineData("abcdef", 3, "abc")]
    [InlineData("ab cd", 3, "ab")]
    public void Cap_cuts_to_the_limit(string value, int max, string expected) =>
        QbmMissingUsers.Cap(value, max).Should().Be(expected);

    [Fact]
    public void Cap_never_splits_a_surrogate_pair() =>
        QbmMissingUsers.Cap("ab😀", 3).Should().Be("ab");
}
