using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using PowerBase.Application.Import.Services;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>Quickbase gives an Address field's six parts the next six field ids (Address 44 → Street 1 45 … Country 50);
/// PowerBase keeps the parts inside the Address field and keeps every other Quickbase id as the Fid. A field PowerBase numbers
/// itself during the app import can land on a part's id (Thryve / VDB "Care Managers": "# of Clients" on 45). In a pipeline
/// file that id is still the part.</summary>
public class QblPipelineAddressIdTests
{
    private static PipelineOnlyField F(int fid, string label, string type = "Text", long? parent = null) =>
        new(fid, label, label, type, fid <= 5, null, parent);

    private static PipelineOnlyTable CareManagers(params PipelineOnlyField[] extra) =>
        new(1, "Care Managers", null, new[] { F(3, "Record ID#"), F(42, "Create Timesheets"), F(44, "Address", "Address") }.Concat(extra).ToList());

    [Fact]
    public void PartIds_FieldPowerBaseNumberedOnStreet1_TheIdIsStillStreet1()
    {
        var table = CareManagers(F(45, "# of Clients", "Number"));

        QblPipelineOnlyBinder.PowerBaseNumbered(table).Should().BeEquivalentTo([45]);
        var parts = QblPipelineOnlyBinder.PartIds(table);
        parts[45].Should().Be((44, "Street1"));
        parts[50].Should().Be((44, "Country"));
        QblPipelineOnlyBinder.TableFieldRef(table, 45).Should().Be("$Field_PB45");
        QblPipelineOnlyBinder.TableFieldRef(table, 42).Should().Be("$Field_42");
    }

    [Fact]
    public void PartIds_SeveralPowerBaseFieldsAfterTheAddress_AllGiveWayToTheParts()
    {
        var table = CareManagers(F(45, "A", "Number"), F(46, "B"));
        QblPipelineOnlyBinder.PowerBaseNumbered(table).Should().BeEquivalentTo([45, 46]);
        QblPipelineOnlyBinder.PartIds(table).Keys.Should().BeEquivalentTo([45, 46, 47, 48, 49, 50]);
    }

    [Fact]
    public void PartIds_NoFieldOnThePartIds_NothingChanges()
    {
        var table = CareManagers(F(51, "After parts"));
        QblPipelineOnlyBinder.PowerBaseNumbered(table).Should().BeEmpty();
        QblPipelineOnlyBinder.PartIds(table).Keys.Should().BeEquivalentTo([45, 46, 47, 48, 49, 50]);
        QblPipelineOnlyBinder.TableFieldRef(table, 51).Should().Be("$Field_51");
    }

    [Fact]
    public void ParentTableOf_ReadsAReferencesParent()
    {
        PipelineOnlyImportService.ParentTableOf("Reference", "{\"relationshipId\":7038,\"parentTableId\":15913}").Should().Be(15913);
        PipelineOnlyImportService.ParentTableOf("Text", "{\"parentTableId\":15913}").Should().BeNull();
        PipelineOnlyImportService.ParentTableOf("Reference", "not json").Should().BeNull();
    }
}
