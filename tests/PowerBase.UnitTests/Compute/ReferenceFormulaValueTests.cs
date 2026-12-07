using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Compute;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Compute;

/// <summary>
/// How a stored formula reads a Reference (ReferenceFormulaValue, PLAN_Unique_Formula_Reference_Key.md): the stored Record ID# when that is
/// the parent's key; the parent's key field (read from the parent row) for a UNIQUE formula; refused for other formulas, calculated References
/// and References converted from another field.
/// </summary>
public class ReferenceFormulaValueTests
{
    private const long Status = 30, Session = 31;

    private static AppField F(long table, int fid, string type, string name, string? settings = null, bool unique = false, bool system = false) =>
        new() { Id = table * 1000 + fid, AppTableId = table, Fid = fid, TypeCode = type, Name = name, Settings = settings, IsUnique = unique, IsSystem = system };

    private static string Ref(long parent, bool calculated = false, int? originalFid = null) =>
        calculated ? JsonSerializer.Serialize(new { ParentTableId = parent, FormulaExpression = "[Code]" })
        : originalFid is int o ? JsonSerializer.Serialize(new { ParentTableId = parent, OriginalFid = o })
        : JsonSerializer.Serialize(new { ParentTableId = parent });

    private static readonly AppField RecordId = F(Status, 3, "Number", "Record ID#", system: true);
    private static readonly AppField Code = F(Status, 6, "Text", "Code");

    private static MaterializeDecision Decide(AppField reference, long? parentKeyFieldId = null, long? displayKeyFieldId = null, bool unique = true,
        bool encrypted = false)
    {
        var formula = F(Session, 20, "Formula", "Session ID",
            JsonSerializer.Serialize(new { Expression = "[Start] & \"/\" & [Related Status]", ResultType = "Text" }), unique: unique);
        var schema = Schema(reference, formula, parentKeyFieldId, displayKeyFieldId, encrypted);
        return MaterializeRules.Evaluate(formula, schema);
    }

    private static ComputeSchema Schema(AppField reference, AppField formula, long? parentKeyFieldId = null, long? displayKeyFieldId = null,
        bool encrypted = false)
    {
        var fields = new List<AppField> { RecordId, Code, F(Session, 6, "Text", "Start"), reference, formula };
        var rels = new List<Relationship> { new() { Id = 1, ParentTableId = Status, ChildTableId = Session, ReferenceFid = 7, DisplayKeyFieldId = displayKeyFieldId } };
        var parents = new Dictionary<long, AppTable> { [Status] = new() { Id = Status, AppId = 1, KeyFieldId = parentKeyFieldId } };
        var parentFields = new Dictionary<long, IReadOnlyList<AppField>> { [Status] = new List<AppField> { RecordId, Code } };
        return new ComputeSchema(fields, new Dictionary<long, long> { [Status] = 1, [Session] = 1 }, encrypted ? new HashSet<long> { 1 } : new HashSet<long>(),
            referenceSources: ReferenceFormulaValue.Sources(fields, rels, parents, parentFields));
    }

    [Fact]
    public void Reference_to_a_parent_keyed_by_Record_ID_is_allowed_and_read_as_stored()
    {
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status)));
        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        var plan = d.Plan.Should().BeOfType<FormulaPlan>().Subject;
        plan.PhysicalReads.Should().Contain(7);
        plan.ParentKeys.Should().BeEmpty();
    }

    [Fact]
    public void Parent_key_set_to_the_Record_ID_field_itself_is_read_as_stored()
    {
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status)), parentKeyFieldId: RecordId.Id);
        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        ((FormulaPlan)d.Plan!).ParentKeys.Should().BeEmpty();
    }

    [Fact]
    public void Unique_formula_reads_a_custom_parent_key_from_the_parent_row()
    {
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status)), parentKeyFieldId: Code.Id);
        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        var key = ((FormulaPlan)d.Plan!).ParentKeys.Should().ContainSingle().Subject;
        key.ReferenceFid.Should().Be(7);
        key.ReferenceColumn.Should().Be("f_7");
        key.ParentTableId.Should().Be(Status);
        key.KeyColumn.Should().Be("f_6");
        key.DecryptAppId.Should().BeNull();
    }

    [Fact]
    public void Relationship_display_key_override_is_the_key_read()
    {
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status)), displayKeyFieldId: Code.Id);
        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        ((FormulaPlan)d.Plan!).ParentKeys.Single().KeyField.Id.Should().Be(Code.Id);
    }

    [Fact]
    public void Encrypted_parent_key_is_decrypted_with_the_parent_app()
    {
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status)), parentKeyFieldId: Code.Id, encrypted: true);
        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        ((FormulaPlan)d.Plan!).ParentKeys.Single().DecryptAppId.Should().Be(1);
    }

    [Fact]
    public void Non_unique_formula_reading_a_custom_parent_key_keeps_the_read_code_path()
    {
        // Only a unique formula reads the parent key itself (plan Q3); any other is worked out by the read code (ProjectedPlan), as before.
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status)), parentKeyFieldId: Code.Id, unique: false);
        d.Plan.Should().NotBeOfType<FormulaPlan>();
    }

    [Fact]
    public void Calculated_reference_is_refused()
    {
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status, calculated: true)));
        d.Outcome.Should().NotBe(MaterializeOutcome.Allowed);
        d.Reason.Should().Contain("calculated Reference");
    }

    [Fact]
    public void Reference_converted_from_another_field_is_refused()
    {
        var d = Decide(F(Session, 7, "Reference", "Related Status", Ref(Status, originalFid: 9)));
        d.Outcome.Should().NotBe(MaterializeOutcome.Allowed);
        d.Reason.Should().Contain("original value");
    }

    [Theory]
    [InlineData("\"S-\" & [Related Status]", "S-10")]
    [InlineData("If([Related Status] = ToText(10), \"yes\", \"no\")", "yes")]
    public void Record_ID_reference_is_evaluated_as_the_shown_parent_Id(string expression, string expected)
    {
        // The report shows a Record ID#-keyed Reference as the stored parent Id ("10"); the stored formula gets the BIGINT 10 and must agree.
        var reference = F(Session, 7, "Reference", "Related Status", Ref(Status));
        var formula = F(Session, 20, "Formula", "Session ID", JsonSerializer.Serialize(new { Expression = expression, ResultType = "Text" }));
        var d = MaterializeRules.Evaluate(formula, Schema(reference, formula));
        var plan = d.Plan.Should().BeOfType<FormulaPlan>().Subject;
        var fields = new List<AppField> { F(Session, 6, "Text", "Start"), reference, formula };
        var row = new Dictionary<string, object?> { ["Id"] = 1L, ["f_6"] = "A", ["f_7"] = 10L };
        new StoredFormulaEvaluator().Evaluate(plan, fields, [row]).Single().Value.Should().Be(expected);
    }

    [Fact]
    public void Unique_formula_depends_on_the_parent_key_and_parent_rows()
    {
        var reference = F(Session, 7, "Reference", "Related Status", Ref(Status));
        var formula = F(Session, 20, "Formula", "Session ID",
            JsonSerializer.Serialize(new { Expression = "[Start] & \"/\" & [Related Status]", ResultType = "Text" }), unique: true);
        var schema = Schema(reference, formula, parentKeyFieldId: Code.Id);
        var graph = DependencyGraph.Build(schema, f => f.Fid == 20 ? new List<long> { 6, 7 } : null);

        graph.InputsOf(new FieldKey(Session, 20)).Should().Contain(new FieldKey(Status, 6)).And.Contain(FieldKey.Rows(Status));
        graph.AffectedBy(Status, [6], rowsChanged: false).Should().Contain(new FieldKey(Session, 20));
    }
}
