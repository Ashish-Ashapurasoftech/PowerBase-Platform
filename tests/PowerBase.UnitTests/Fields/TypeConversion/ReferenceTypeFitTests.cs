using FluentAssertions;
using PowerBase.Application.Fields.TypeConversion;

namespace PowerBase.UnitTests.Fields.TypeConversion;

public class ReferenceTypeFitTests
{
    [Theory]
    [InlineData("RecordId", "Currency", true)]
    [InlineData("Number", "Percent", true)]
    [InlineData("Number", "Formula_Number", true)]
    [InlineData("Number", "Text", false)]
    [InlineData("Date", "DateTime", true)]
    [InlineData("Date", "Formula_DateTime", true)]
    [InlineData("Text", "SingleSelect", true)]
    [InlineData("Email", "Formula_Text", true)]
    [InlineData("Text", "Number", false)]
    public void Fits_FollowsTheKeyFamilies(string key, string target, bool fits) =>
        ReferenceTypeFit.Fits(key, target).Should().Be(fits);
}
