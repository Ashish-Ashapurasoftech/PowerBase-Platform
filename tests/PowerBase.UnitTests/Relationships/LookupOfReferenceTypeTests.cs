using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Relationships;

/// <summary>A lookup of a Reference shows the parent key that Reference holds: Text for a table keyed by a text
/// "Program ID" (as Quickbase shows "Session - Related Program"), Number only for one keyed by Record ID#.</summary>
public class LookupOfReferenceTypeTests
{
    private static AppField Reference(string? resultTypeCode) => new()
    {
        Id = 1, Fid = 12, TypeCode = "Reference",
        Settings = resultTypeCode is null ? "{\"relationshipId\":4}" : $"{{\"relationshipId\":4,\"resultTypeCode\":\"{resultTypeCode}\"}}",
    };

    [Theory]
    [InlineData("Text", "Text")]
    [InlineData("Date", "Date")]
    [InlineData("Number", "Reference")]
    [InlineData(null, "Reference")]
    public void LookupOfReference_TakesTheKeyTypeItHolds(string? referenceType, string expected) =>
        Assert.Equal(expected, FieldValueTypes.OfLookupSource(Reference(referenceType)));

    [Fact]
    public void LookupOfReference_IsLabelledByTheKeyType()
    {
        var lookupType = FieldValueTypes.OfLookupSource(Reference("Text"));
        Assert.Equal("Text (Lookup)", RelationshipTypeLabel.Of("Lookup", $"{{\"resultTypeCode\":\"{lookupType}\"}}"));
        Assert.Equal("Number (Lookup)", RelationshipTypeLabel.Of("Lookup", "{\"resultTypeCode\":\"Reference\"}"));
    }

    [Fact]
    public void OtherSources_AreUnchanged() =>
        Assert.Equal("Currency", FieldValueTypes.OfLookupSource(new AppField { Id = 2, Fid = 7, TypeCode = "Currency" }));
}
