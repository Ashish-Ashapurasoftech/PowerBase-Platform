using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Compute;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Compute;
using Xunit;

namespace PowerBase.UnitTests.Compute;

/// <summary>
/// A stored formula reading a text Lookup of a plain parent field reads it whole from the parent row (LookupParentRead), instead of being
/// refused because the Lookup's own c_ is a 400-character sort key. Everything else keeps the earlier rules.
/// </summary>
public class FormulaLookupParentReadTests
{
    private const long Client = 40, Session = 41;

    private static AppField F(long table, int fid, string type, string name, string? settings = null, bool unique = false, bool encrypted = false) =>
        new() { Id = table * 1000 + fid, AppTableId = table, Fid = fid, TypeCode = type, Name = name, Settings = settings, IsUnique = unique, IsEncrypted = encrypted,
            PhysicalColumnName = "f_" + fid };

    private static string LookupSettings(long parent, int refFid, int sourceFid, string sourceType, string? subField = null) =>
        JsonSerializer.Serialize(new { SourceTableId = parent, ReferenceFid = refFid, SourceFid = sourceFid, SourceTypeCode = sourceType, SourceSubField = subField });

    private static string FormulaSettings(string expression, string type = "Text") => JsonSerializer.Serialize(new { Expression = expression, ResultType = type });

    private sealed record Setup(ComputeSchema Schema, AppField Formula, AppField Lookup);

    /// <param name="sourceType">The parent source field's type ("Formula" makes it calculated).</param>
    private static Setup Build(string sourceType = "Text", string referenceType = "Reference", bool unique = false, bool encrypted = false,
        string? subField = null, int sourceFid = 6, string lookupValueType = "Text")
    {
        var parentName = F(Client, 6, sourceType, "Name", sourceType.StartsWith("Formula") ? FormulaSettings("\"x\"") : null, encrypted: encrypted);
        var reference = F(Session, 7, referenceType, "Related Client", JsonSerializer.Serialize(new { ParentTableId = Client }));
        var lookup = F(Session, 15, "Lookup", "Client - Name", LookupSettings(Client, 7, sourceFid, lookupValueType, subField));
        var start = F(Session, 8, "Text", "Code");
        var formula = F(Session, 9, "Formula", "Session Label",
            FormulaSettings("\"TS-\" & [Client - Name] & \"-\" & [Code]"), unique: unique);
        var fields = new List<AppField> { parentName, reference, lookup, start, formula };
        var schema = new ComputeSchema(fields, new Dictionary<long, long> { [Client] = 1, [Session] = 1 },
            encrypted ? new HashSet<long> { 1 } : new HashSet<long>());
        return new Setup(schema, formula, lookup);
    }

    /// <summary>The formula's decision, with the lookup's own decision first (callers evaluate in topological order).</summary>
    private static MaterializeDecision Decide(Setup s)
    {
        var lookupDecision = MaterializeRules.Evaluate(s.Lookup, s.Schema);
        return MaterializeRules.Evaluate(s.Formula, s.Schema, decided: k => k == new FieldKey(Session, 15) ? lookupDecision : null);
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("TextMultiLine")]
    [InlineData("Email")]
    [InlineData("Phone")]
    [InlineData("Url")]
    [InlineData("SingleSelect")]
    public void Text_lookup_of_a_plain_parent_field_is_read_from_the_parent_row(string sourceType)
    {
        var d = Decide(Build(sourceType));

        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        var plan = d.Plan.Should().BeOfType<FormulaPlan>().Subject;
        plan.StoredReads.Should().BeEmpty("the lookup's c_ is a cut sort key and is never read");
        var read = plan.LookupReads.Should().ContainSingle().Subject;
        read.LookupFid.Should().Be(15);
        read.ReferenceFid.Should().Be(7);
        read.ReferenceColumn.Should().Be("f_7");
        read.ParentTableId.Should().Be(Client);
        read.SourceColumn.Should().Be("f_6");
        read.DecryptAppId.Should().BeNull();
        read.RowKey.Should().Be("lk_15");
        plan.PhysicalReads.Should().Equal(8);
    }

    [Fact]
    public void Encrypted_parent_source_is_decrypted_with_the_parent_app()
    {
        var d = Decide(Build(encrypted: true));
        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        ((FormulaPlan)d.Plan!).LookupReads.Single().DecryptAppId.Should().Be(1);
    }

    [Fact]
    public void Unique_formula_reading_a_lookup_is_still_refused()
    {
        var d = Decide(Build(unique: true));
        d.Outcome.Should().NotBe(MaterializeOutcome.Allowed);
        d.Reason.Should().Contain("unique formula");
    }

    [Fact]
    public void Lookup_of_a_calculated_parent_field_keeps_the_earlier_rules()
    {
        var d = Decide(Build(sourceType: "Formula"));
        (d.Plan as FormulaPlan)?.LookupReads.Should().BeEmpty();
        (d.Plan is FormulaPlan).Should().BeFalse();
    }

    [Fact]
    public void Lookup_through_an_unlinked_reference_is_not_read_from_the_parent()
    {
        var d = Decide(Build(referenceType: "Number"));
        (d.Plan is FormulaPlan).Should().BeFalse();
    }

    [Fact]
    public void Lookup_of_an_address_part_is_not_read_from_the_parent()
    {
        var d = Decide(Build(subField: "city"));
        (d.Plan is FormulaPlan).Should().BeFalse();
    }

    [Fact]
    public void Lookup_of_a_system_field_is_not_read_from_the_parent()
    {
        var d = Decide(Build(sourceFid: 3, lookupValueType: "Number"));
        (d.Plan as FormulaPlan)?.LookupReads.Should().BeEmpty();
    }

    [Fact]
    public void Number_lookup_that_is_stored_keeps_the_chain_through_its_c_column()
    {
        // Unchanged: an exact (non-text) stored lookup is still read from its own c_ column.
        var d = Decide(Build(sourceType: "Number", lookupValueType: "Number"));
        d.Outcome.Should().Be(MaterializeOutcome.Allowed);
        var plan = (FormulaPlan)d.Plan!;
        plan.StoredReads.Should().Equal(15);
        plan.LookupReads.Should().BeEmpty();
    }

    // ── which rows a change makes stale ─────────────────────────────────────────────────────────────────

    private static PowerBase.Infrastructure.Compute.ComputeModel LiveModel()
    {
        var s = Build();
        s.Formula.MaterializeMode = PowerBase.Domain.Constants.MaterializeModes.On;
        s.Formula.MaterializeState = PowerBase.Domain.Constants.MaterializeStates.Ready;
        return new PowerBase.Infrastructure.Compute.ComputeModel(s.Schema);
    }

    private static PowerBase.Infrastructure.Compute.ComputeTableProcessor.ChangeSet Change(int fid, long recordId) =>
        new(false, [fid], false, [recordId], new Dictionary<int, IReadOnlySet<long>>());

    [Fact]
    public void A_parent_rename_recomputes_the_formula_on_its_children()
    {
        var targets = PowerBase.Infrastructure.Compute.ComputeTableProcessor.Targets(LiveModel(), Client, Change(6, 1));
        targets.Should().ContainSingle(t => t.Plan.Fid == 9).Which.Scope.Should().BeEquivalentTo(new WriteScope.ChildrenOf([1]));
    }

    [Fact]
    public void A_child_moving_to_another_parent_recomputes_that_row()
    {
        var targets = PowerBase.Infrastructure.Compute.ComputeTableProcessor.Targets(LiveModel(), Session, Change(7, 500));
        targets.Should().ContainSingle(t => t.Plan.Fid == 9).Which.Scope.Should().BeEquivalentTo(new WriteScope.Rows([500]));
    }

    [Fact]
    public void A_deleted_parent_recomputes_the_formula_on_its_children()
    {
        var change = new PowerBase.Infrastructure.Compute.ComputeTableProcessor.ChangeSet(false, [], true, [1], new Dictionary<int, IReadOnlySet<long>>());
        var targets = PowerBase.Infrastructure.Compute.ComputeTableProcessor.Targets(LiveModel(), Client, change);
        targets.Should().ContainSingle(t => t.Plan.Fid == 9).Which.Scope.Should().BeEquivalentTo(new WriteScope.ChildrenOf([1]));
    }

    [Fact]
    public void An_unrelated_parent_field_change_does_not_recompute_the_formula()
    {
        PowerBase.Infrastructure.Compute.ComputeTableProcessor.Targets(LiveModel(), Client, Change(99, 1)).Should().BeEmpty();
    }

    [Fact]
    public void The_build_waits_for_parent_changes_too()
    {
        var plan = (FormulaPlan)LiveModel().Decisions[new FieldKey(Session, 9)].Decision.Plan!;
        PowerBase.Infrastructure.Compute.MaterializeBuilder.InputTables(plan).Should().BeEquivalentTo(new[] { Session, Client });
        PowerBase.Infrastructure.Compute.MaterializedColumnWriter.ParentReferenceColumns(plan).Should().Equal("f_7");
    }

    [Fact]
    public void Evaluator_seeds_the_whole_parent_value_longer_than_the_sort_key()
    {
        var s = Build();
        var plan = (FormulaPlan)Decide(s).Plan!;
        var longName = new string('a', 450);
        var rows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["Id"] = 5L, ["f_7"] = 1L, ["f_8"] = "X", [plan.LookupReads[0].RowKey] = longName },
            new Dictionary<string, object?> { ["Id"] = 6L, ["f_7"] = null, ["f_8"] = "Y", [plan.LookupReads[0].RowKey] = null }
        };

        var values = new StoredFormulaEvaluator().Evaluate(plan, s.Schema.FieldsOf(Session), rows);

        ((string?)values.Single(v => v.Id == 5).Value).Should().Be("TS-" + longName + "-X", "the formula sees the whole parent value, not a 400-character cut");
        ((string?)values.Single(v => v.Id == 6).Value).Should().Be("TS--Y", "no parent: the lookup is blank, as in the report");
    }
}
