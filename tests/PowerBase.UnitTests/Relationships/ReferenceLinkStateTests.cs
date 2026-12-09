using FluentAssertions;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Relationships;

public class ReferenceLinkStateTests
{
    private static AppField Field(int fid, string typeCode, bool deleted = false) =>
        new() { Id = fid, Fid = fid, Name = $"F{fid}", TypeCode = typeCode, IsDeleted = deleted };

    [Fact]
    public void IsLinked_Reference_True() =>
        ReferenceLinkState.IsLinked(Field(10, "Reference")).Should().BeTrue();

    [Theory]
    [InlineData("Text")]
    [InlineData("Number")]
    [InlineData("MultiSelect")]
    [InlineData("ReportLink")]
    [InlineData("Formula_Text")]
    public void IsLinked_TextField_False(string typeCode) =>
        ReferenceLinkState.IsLinked(Field(10, typeCode)).Should().BeFalse();

    [Fact]
    public void IsLinked_Deleted_False() =>
        ReferenceLinkState.IsLinked(Field(10, "Reference", deleted: true)).Should().BeFalse();

    [Fact]
    public void IsLinked_Missing_False()
    {
        ReferenceLinkState.IsLinked((AppField?)null).Should().BeFalse();
        ReferenceLinkState.IsLinked(new List<AppField> { Field(11, "Reference") }, 10).Should().BeFalse();
    }

    [Fact]
    public void IsLinked_ByFid_FindsTheField()
    {
        var fields = new List<AppField> { Field(10, "Text"), Field(11, "Reference") };
        ReferenceLinkState.IsLinked(fields, 11).Should().BeTrue();
        ReferenceLinkState.IsLinked(fields, 10).Should().BeFalse();
    }
}
