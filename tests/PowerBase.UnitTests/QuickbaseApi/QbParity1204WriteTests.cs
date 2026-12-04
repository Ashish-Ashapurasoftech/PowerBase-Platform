using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Services;
using PowerBase.API.QuickbaseApi.Xml;
using PowerBase.Application.Reports;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>Parity measured on the live realm 2026-12-04 ("PB Parity All Types" table in the ysl Test app).</summary>
public class QbParity1204WriteTests
{
    private static IQueryCollection Query(params (string, string)[] items) =>
        new QueryCollection(items.ToDictionary(i => i.Item1, i => new StringValues(i.Item2)));

    [Theory]
    [InlineData("API_DoQuery", null, "API_DoQuery")]
    [InlineData(null, "API_DoQuery", "API_DoQuery")]
    [InlineData("API_GetSchema", "API_DoQueryCount", "API_GetSchema")]
    [InlineData("", "API_GetSchema", "API_GetSchema")]
    public void Action_ComesFromA_ThenAct(string? a, string? act, string expected)
    {
        var items = new List<(string, string)>();
        if (a is not null) items.Add(("a", a));
        if (act is not null) items.Add(("act", act));
        QbXmlRequest.Parse("db1", null, Query(items.ToArray()), null).Action.Should().Be(expected);
    }

    [Fact]
    public void Action_ActParameterNameIsCaseInsensitive() =>
        QbXmlRequest.Parse("db1", null, Query(("ACT", "API_DoQuery")), null).Action.Should().Be("API_DoQuery");

    [Theory]
    [InlineData("5551112222", "(555) 111-2222")]
    [InlineData("555.111.2222", "(555) 111-2222")]
    [InlineData("+1 555 111 2222", "+1 (555) 111-2222")]
    [InlineData("15551112222", "1 (555) 111-2222")]
    [InlineData("12345", "1-2345")]
    [InlineData("1234567", "123-4567")]
    [InlineData("12345678", "(1) 234-5678")]
    [InlineData("555111222233", "55 (511) 122-2233")]
    [InlineData("5551112222x12", "(555) 111-2222 x12")]
    [InlineData("555 111 2222 ext 9", "(555) 111-2222 x9")]
    [InlineData("+5551112222", "+ (555) 111-2222")]
    [InlineData("x12", " x12")]
    [InlineData("1234", "1234")]
    [InlineData("abc", "")]
    [InlineData("555 111 2222 X 7", "5 (551) 112-2227")]
    public void Phone_IsStoredLikeQuickbase(string input, string expected) => QbInputValues.Phone(input).Should().Be(expected);

    private static List<FilterCondition> Leaves(FilterGroup g) =>
        g.Nodes.SelectMany(n => n.Group is { } sub ? Leaves(sub) : n.Condition is { } c ? new List<FilterCondition> { c } : new()).ToList();

    private static readonly HashSet<int> Known = new() { 3, 6, 11 };

    [Theory]
    [InlineData("{6.EW.'son'}")]
    [InlineData("{6.XEW.'son'}")]   // Quickbase does not negate XEW
    [InlineData("{6.ew.'son'}")]
    public void EndsWith_BecomesEndsWith(string where)
    {
        var c = Leaves(QbWhereParser.Parse(where, Known)).Single();
        c.Operator.Should().Be("endsWith");
        c.Value.Should().Be("son");
        c.FieldId.Should().Be(6);
    }

    [Fact]
    public void TrueValue_IsEquals()
    {
        var tv = Leaves(QbWhereParser.Parse("{6.TV.'Alpha'}", Known)).Single();
        (tv.Operator, tv.Value).Should().Be(("eq", "Alpha"));
        var xtv = Leaves(QbWhereParser.Parse("{6.XTV.'Alpha'}", Known)).First();
        (xtv.Operator, xtv.Value).Should().Be(("ne", "Alpha"));
    }

    [Theory]
    [InlineData("{6.TV.''}", "isEmpty")]      // nothing
    [InlineData("{6.XTV.''}", "isNotEmpty")]  // everything
    [InlineData("{6.ZZ.'a'}", "isNotEmpty")]  // unknown operator: everything
    [InlineData("{99.EX.'a'}", "isEmpty")]    // unknown field: nothing
    public void SpecialCases_BecomeRecordIdBlankTests(string where, string op)
    {
        var c = Leaves(QbWhereParser.Parse(where, Known)).Single();
        c.FieldId.Should().Be(3);
        c.Operator.Should().Be(op);
    }

    [Fact]
    public void QuotedFieldId_IsRead() =>
        Leaves(QbWhereParser.Parse("{'6'.EX.'Alpha'}", Known)).Single().FieldId.Should().Be(6);

    [Fact]
    public void FileVersion_MissingUsesQuickbaseTexts()
    {
        var none = Array.Empty<QbFileService.Version>();
        FluentActions.Invoking(() => QbFileService.Pick(none, 1, 24)).Should().Throw<QbApiException>()
            .Where(e => e.StatusCode == 404 && e.Description == "The file doesn't exist or has been deleted");
        FluentActions.Invoking(() => QbFileService.Pick(none, 1, 24, forDelete: true)).Should().Throw<QbApiException>()
            .Where(e => e.Description == "Version not found.");
    }

    [Fact]
    public void PathIds_MustBeIntegers() =>
        FluentActions.Invoking(() => QbFileService.ParsePathInt("abc", "recordId")).Should().Throw<QbApiException>()
            .Where(e => e.StatusCode == 400 && e.Description == "'recordId' must be integer");

    [Theory]
    [InlineData(0L, "a")]
    [InlineData(1L, "b")]
    [InlineData(24L, "2")]
    [InlineData(31L, "9")]
    [InlineData(32L, "ba")]
    public void FileUrl_UsesQuickbaseBase32(long n, string expected)
    {
        QbFileUrl.Encode(n).Should().Be(expected);
        QbFileUrl.Decode(expected).Should().Be(n);
    }

    [Fact]
    public void FileUrl_FromRestUrl_IsQuickbaseUpLink() =>
        QbFileUrl.FromRestUrl("/files/bwi95mhkb/1/24/1", "alpha.txt").Should().Be("/up/bwi95mhkb/g/rb/e2/va/alpha.txt");

    [Fact]
    public void RoleNumbers_FollowQuickbase()
    {
        Guid a = Guid.NewGuid(), p = Guid.NewGuid(), v = Guid.NewGuid(), c = Guid.NewGuid();
        var n = QbRoleNumbers.Of(new (long, Guid, bool)[] { (1, a, true), (2, p, true), (3, v, true), (4, c, false) });
        n[v].Should().Be(10); n[p].Should().Be(11); n[a].Should().Be(12); n[c].Should().Be(13);
    }

    [Fact]
    public void RoleNumbers_StayStableWhenRolesAreAddedOrDeleted()
    {
        Guid a = Guid.NewGuid(), p = Guid.NewGuid(), v = Guid.NewGuid(), c1 = Guid.NewGuid(), c2 = Guid.NewGuid(), c3 = Guid.NewGuid();
        var before = QbRoleNumbers.Of(new (long, Guid, bool)[] { (10, a, true), (11, p, true), (12, v, true), (20, c1, false), (25, c2, false) });
        var after = QbRoleNumbers.Of(new (long, Guid, bool)[] { (10, a, true), (11, p, true), (12, v, true), (20, c1, false), (25, c2, false), (30, c3, false) });
        after[c2].Should().Be(before[c2]); after[c3].Should().Be(15);
    }

    [Fact]
    public void FieldZero_ContainsBlank_IsEveryRecord()
    {
        var c = Leaves(QbWhereParser.Parse("{0.CT.''}", Known)).Single();
        (c.FieldId, c.Operator).Should().Be((3, "isNotEmpty"));
    }

    [Fact]
    public void FieldZero_OtherTest_IsAnyField() =>
        Leaves(QbWhereParser.Parse("{0.EX.'zz'}", Known)).Select(c => c.FieldId).Should().Contain(new long[] { 6, 11 });
}
