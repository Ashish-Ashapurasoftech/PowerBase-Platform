using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// The pruning rules are derived from the report and the field list only: every test builds its own shape of table, and none depends on
/// a table, field name or field type of a particular app.
/// </summary>
public class ReportFieldPruningTests
{
    private static AppField F(int fid, string type, string? settings = null, bool system = false) =>
        new() { Id = fid, Fid = fid, Name = $"F{fid}", TypeCode = type, Settings = settings, IsSystem = system };

    private static string LookupVia(int referenceFid) => $"{{\"sourceTableId\":5,\"referenceFid\":{referenceFid},\"sourceFid\":7}}";

    /// <summary>System fields, two references each with a lookup, a summary, two formulas and two plain stored fields.</summary>
    private static List<AppField> Table() =>
    [
        F(1, "DateTime", system: true),
        F(3, "Number", system: true),
        F(10, "Reference"),
        F(11, "Lookup", LookupVia(10)),
        F(12, "Text"),
        F(13, "Text"),
        F(14, "Reference"),
        F(15, "Lookup", LookupVia(14)),
        F(16, "Summary", "{\"childTableId\":9,\"referenceFid\":2,\"function\":\"Count\"}"),
        F(17, "Formula_Text", "{\"expression\":\"ToText([fid_1])\"}"),
        F(18, "Formula_Number", "{\"expression\":\"1\"}"),
    ];

    private static IEnumerable<AppField> Group(List<AppField> fields, params int[] fids) => fields.Where(f => fids.Contains(f.Fid!.Value));

    private static FilterGroup Where(long fid) => new()
    {
        Logic = "and",
        Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = "eq", Value = "x" } }],
    };

    [Fact]
    public void UsedFids_TakesGroupAggregationAndFilterFieldsOnly()
    {
        var fields = Table();
        var used = ReportFieldPruning.UsedFids(fields, Group(fields, 11, 12), seriesField: null,
            [new SummaryAggregation { FieldId = 13 }], Where(12), Substitute.For<IFormulaProjector>());

        used.Should().BeEquivalentTo(new long[] { 11, 12, 13 });
    }

    [Fact]
    public void UsedFids_IncludesTheSeriesField()
    {
        var fields = Table();
        var used = ReportFieldPruning.UsedFids(fields, Group(fields, 12), fields.First(f => f.Fid == 15), [], null, Substitute.For<IFormulaProjector>());

        used.Should().BeEquivalentTo(new long[] { 12, 15 });
    }

    [Fact]
    public void UsedFids_IncludesTheFieldAConditionComparesTo()
    {
        var fields = Table();
        var filter = new FilterGroup
        {
            Logic = "and",
            Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 12, Operator = "eq", ValueMode = "field", ValueFieldId = 13 } }],
        };

        var used = ReportFieldPruning.UsedFids(fields, Group(fields, 11), null, [], filter, Substitute.For<IFormulaProjector>());

        used.Should().BeEquivalentTo(new long[] { 11, 12, 13 });
    }

    [Fact]
    public void UsedFids_AddsWhatTheFormulasRead()
    {
        var fields = Table();
        var projector = Substitute.For<IFormulaProjector>();
        projector.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IEnumerable<long>>())
            .Returns(new HashSet<long> { 17, 1, 13 });

        var used = ReportFieldPruning.UsedFids(fields, Group(fields, 17), null, [], null, projector);

        used.Should().BeEquivalentTo(new long[] { 17, 1, 13 });
    }

    [Fact]
    public void UsedFids_IsNull_WhenAFormulasReadsCannotBeListed()
    {
        var fields = Table();
        var projector = Substitute.For<IFormulaProjector>();
        projector.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IEnumerable<long>>()).Returns((IReadOnlySet<long>?)null);

        ReportFieldPruning.UsedFids(fields, Group(fields, 17), null, [], null, projector).Should().BeNull();
    }

    [Fact]
    public void UsedFids_IsNull_WhenTheDependencySetDoesNotHoldTheFormulaItStartedFrom()
    {
        var fields = Table();
        var projector = Substitute.For<IFormulaProjector>();
        projector.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IEnumerable<long>>())
            .Returns(new HashSet<long> { 1 });

        ReportFieldPruning.UsedFids(fields, Group(fields, 17), null, [], null, projector).Should().BeNull();
    }

    [Fact]
    public void FieldsToProject_KeepsOnlyTheRelationalFieldsTheReportUses()
    {
        var fields = Table();

        var projected = ReportFieldPruning.FieldsToProject(fields, new HashSet<long> { 11, 12 });

        projected.Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 3, 11, 12, 13, 17, 18 });
    }

    [Fact]
    public void FieldsToRead_AddsTheReferenceColumnOfALookup_KeepsSystemFields_AndDropsTheRest()
    {
        var fields = Table();

        var read = ReportFieldPruning.FieldsToRead(fields, new HashSet<long> { 11, 12 });

        read.Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 3, 10, 11, 12 });
    }

    [Fact]
    public void FieldsForFormulas_DropsFormulasTheReportDoesNotUse()
    {
        var fields = Table();

        var forFormulas = ReportFieldPruning.FieldsForFormulas(fields, new HashSet<long> { 17 });

        forFormulas.Select(f => f.Fid!.Value).Should().Contain(17).And.NotContain(18);
        forFormulas.Where(f => f.TypeCode is not ("Formula_Text" or "Formula_Number")).Should().HaveCount(fields.Count - 2);
    }

    [Fact]
    public void WithoutAUsedSet_EveryFieldIsKept()
    {
        var fields = Table();

        ReportFieldPruning.FieldsToRead(fields, null).Should().BeSameAs(fields);
        ReportFieldPruning.FieldsToProject(fields, null).Should().BeSameAs(fields);
        ReportFieldPruning.FieldsForFormulas(fields, null).Should().BeSameAs(fields);
    }

    [Fact]
    public void ADifferentTableGivesADifferentAnswer_NothingIsTiedToOneShape()
    {
        // No lookups, no references: a plain table with a Date Created group and one formula nobody asked for.
        List<AppField> fields =
        [
            F(1, "DateTime", system: true),
            F(20, "Text"),
            F(21, "Number"),
            F(22, "Formula_Text", "{\"expression\":\"1\"}"),
        ];

        var used = ReportFieldPruning.UsedFids(fields, Group(fields, 20), null, [new SummaryAggregation { FieldId = 21 }], null, Substitute.For<IFormulaProjector>());

        used.Should().BeEquivalentTo(new long[] { 20, 21 });
        ReportFieldPruning.FieldsToRead(fields, used).Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 20, 21 });
        ReportFieldPruning.FieldsForFormulas(fields, used).Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 20, 21 });
    }
}
