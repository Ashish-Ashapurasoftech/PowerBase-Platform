using FluentAssertions;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Records;

/// <summary>A Lookup links to the parent record its Reference points at (the "__rid" entry) — but not when that field was converted to
/// Text and merely holds "8" (a parent row 8 exists).</summary>
public class RecordResultLookupLinkTests
{
    private static AppField Lookup() => new()
    {
        Id = 10, Fid = 10, Name = "Dept Name", TypeCode = "Lookup",
        Settings = """{"referenceFid":7,"sourceTableId":2,"sourceFid":9,"sourceTypeCode":"Text"}""",
    };

    private static AppField Reference(string typeCode) => new() { Id = 7, Fid = 7, Name = "Related Department", TypeCode = typeCode };

    private static Dictionary<string, object?> Row() => new()
    {
        ["PublicId"] = Guid.NewGuid(), ["CreatedOn"] = DateTime.UtcNow, ["CreatedBy"] = 21L, ["f_7"] = "8",
    };

    [Fact]
    public void FromRow_LookupThroughALinkedReference_CarriesTheParentRecordId()
    {
        var result = RecordResult.FromRow(Row(), [Reference("Reference"), Lookup()], computedValues: new Dictionary<long, object?> { [10] = "Sales" });

        result.Fields["10__rid"].Should().Be(8L);
    }

    [Fact]
    public void FromRow_WhenReferenceIsUnlinked_LookupCarriesNoParentRecordId()
    {
        var result = RecordResult.FromRow(Row(), [Reference("Text"), Lookup()], computedValues: new Dictionary<long, object?> { [10] = "Sales" });

        result.Fields.Should().NotContainKey("10__rid");
    }

    [Fact]
    public void FromRow_WhenReferenceIsUnlinkedAndNotAmongTheFields_LookupCarriesNoParentRecordId()
    {
        // A report shows only the Lookup; its reference (Text now, "8") is read with the row but is not a report column.
        var result = RecordResult.FromRow(Row(), [Lookup()], computedValues: new Dictionary<long, object?> { [10] = "Sales" },
            tableFields: [Reference("Text"), Lookup()]);

        result.Fields.Should().NotContainKey("10__rid");
    }

    [Fact]
    public void FromRow_WhenReferenceIsLinkedAndNotAmongTheFields_LookupCarriesTheParentRecordId()
    {
        var result = RecordResult.FromRow(Row(), [Lookup()], computedValues: new Dictionary<long, object?> { [10] = "Sales" },
            tableFields: [Reference("Reference"), Lookup()]);

        result.Fields["10__rid"].Should().Be(8L);
    }
}
