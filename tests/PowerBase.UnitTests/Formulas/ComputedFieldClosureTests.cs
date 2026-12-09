using FluentAssertions;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Entities;
using PowerBase.Formula;
using Xunit;

namespace PowerBase.UnitTests.Formulas;

/// <summary>2026-12-08: a record read that names its fields projects only the computed fields it needs.</summary>
public class ComputedFieldClosureTests
{
    private static AppField Stored(int fid, string label, string type = "Text") =>
        new() { Id = fid, Fid = fid, Name = $"S_{fid}", Label = label, TypeCode = type };

    private static AppField Formula(int fid, string label, string expression, string resultType = "Number") =>
        new() { Id = fid, Fid = fid, Name = $"C_{fid}", Label = label, TypeCode = "Formula", Settings = $"{{\"resultType\":\"{resultType}\",\"expression\":\"{expression}\"}}" };

    private static AppField Summary(int fid, string label) => new() { Id = fid, Fid = fid, Name = $"Sum_{fid}", Label = label, TypeCode = "Summary" };
    private static AppField Lookup(int fid, string label) => new() { Id = fid, Fid = fid, Name = $"Lk_{fid}", Label = label, TypeCode = "Lookup" };

    private static readonly FormulaEngine Engine = new();

    private static List<long> Fids(IEnumerable<AppField> fs) => fs.Select(f => (long)f.Fid!.Value).OrderBy(f => f).ToList();

    [Fact]
    public void OnlyStoredFieldsAsked_DropsEverySummaryAndFormula()
    {
        var fields = new List<AppField> { Stored(3, "Record ID#", "Number"), Stored(6, "Name"), Summary(10, "Total"), Formula(11, "Double", "[Total] * 2") };
        Fids(ComputedFieldClosure.FieldsToProject(fields, new long[] { 3, 6 }, Engine)).Should().Equal(3, 6);
    }

    [Fact]
    public void FormulaAsked_KeepsTheSummaryItReads_NotOtherSummaries()
    {
        var fields = new List<AppField> { Stored(3, "Record ID#", "Number"), Summary(10, "Total"), Summary(12, "Other"), Formula(11, "Double", "[Total] * 2") };
        Fids(ComputedFieldClosure.FieldsToProject(fields, new long[] { 3, 11 }, Engine)).Should().Equal(3, 10, 11);
    }

    [Fact]
    public void FormulaChain_IsFollowedTransitively()
    {
        var fields = new List<AppField> { Lookup(20, "Parent Rate"), Formula(21, "A", "[Parent Rate] + 1"), Formula(22, "B", "[A] * 3"), Summary(23, "Unused") };
        Fids(ComputedFieldClosure.FieldsToProject(fields, new long[] { 22 }, Engine)).Should().Equal(20, 21, 22);
    }

    [Fact]
    public void FormulaThatDoesNotCompile_StillKeepsItsBracketReferences()
    {
        // [Var] is an app variable unknown to this compile → compile error; [Total] must still be kept.
        var fields = new List<AppField> { Summary(10, "Total"), Formula(11, "Mixed", "[Total] + [Var]"), Summary(12, "Other") };
        Fids(ComputedFieldClosure.FieldsToProject(fields, new long[] { 11 }, Engine)).Should().Equal(10, 11);
    }

    [Fact]
    public void DynamicFieldReference_KeepsEveryField()
    {
        var fields = new List<AppField> { Stored(6, "Config", "Number"), Summary(10, "Total"), Formula(11, "Dyn", "GetFieldValue([Config])") };
        ComputedFieldClosure.FieldsToProject(fields, new long[] { 11 }, Engine).Should().HaveCount(3);
    }

    [Fact]
    public void WithoutEngine_BracketScanStillWorks()
    {
        var fields = new List<AppField> { Summary(10, "Total"), Formula(11, "Double", "[Total] * 2"), Summary(12, "Other") };
        Fids(ComputedFieldClosure.FieldsToProject(fields, new long[] { 11 }, null)).Should().Equal(10, 11);
    }

    [Fact]
    public void FormulaReadingItself_DoesNotLoop()
    {
        var fields = new List<AppField> { Formula(11, "Self", "[Self] + 1") };
        Fids(ComputedFieldClosure.FieldsToProject(fields, new long[] { 11 }, Engine)).Should().Equal(11);
    }
}
