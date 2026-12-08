using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Formulas;

/// <summary>
/// Report pruning asks <see cref="FormulaProjector.GetFormulaDependencies"/> what a formula reads. A formula that names an app variable
/// (<c>[var_5|Tax]</c>) does not compile without the variables: it used to be read as "reads nothing", so the fields it needs were
/// dropped from the report (PB-02 / C-13). It is now compiled with the app's variable schema, and any compile error is "unknown".
/// </summary>
public class FormulaDependenciesVariablesTests
{
    private const long AppId = 7;

    private static AppField Plain(int fid, string typeCode = "Number") =>
        new() { Id = fid, Fid = fid, Name = $"C_{fid}", Label = $"F{fid}", TypeCode = typeCode, AppTableId = 3 };

    private static AppField FormulaField(int fid, string expression, string typeCode = "Formula_Number") =>
        new() { Id = fid, Fid = fid, Name = $"C_{fid}", Label = $"F{fid}", TypeCode = typeCode, Settings = $"{{\"expression\":\"{expression}\"}}", AppTableId = 3 };

    private static readonly AppVariable[] Variables =
    [
        new() { Id = 5, Name = "Tax", Value = "0.18" },
        new() { Id = 6, Name = "Rate", Value = "5" },
    ];

    private static IAppVariableRepository Repo()
    {
        var repo = Substitute.For<IAppVariableRepository>();
        repo.ListAsync(AppId, Arg.Any<CancellationToken>()).Returns(Variables);
        return repo;
    }

    private static FormulaProjector NewProjector(IAppVariableRepository? variables)
    {
        var qc = Substitute.For<IQueryContext>();
        qc.UserId.Returns(0L);
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var tables = Substitute.For<IAppTableRepository>();
        tables.GetByIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new AppTable { AppId = AppId });
        return new FormulaProjector(
            new FormulaEngine(), qc, runtime, tables, Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IAppRepository>(), variables);
    }

    [Fact]
    public void A_formula_that_reads_an_app_variable_still_lists_the_fields_it_reads()
    {
        var fields = new List<AppField> { Plain(14), Plain(15), FormulaField(30, "ToNumber([var_5|Tax]) * [fid_14|Quantity]") };

        var deps = NewProjector(Repo()).GetFormulaDependencies(fields, [30]);

        deps.Should().NotBeNull().And.BeEquivalentTo(new long[] { 30, 14 }, "the variable is not a field, but [fid_14] is an input");
    }

    [Fact]
    public void A_formula_that_reads_only_a_variable_needs_no_other_field()
    {
        var fields = new List<AppField> { Plain(14), FormulaField(31, "[var_6|Rate]", "Formula_Text") };

        NewProjector(Repo()).GetFormulaDependencies(fields, [31]).Should().BeEquivalentTo(new long[] { 31 });
    }

    [Fact]
    public void A_variable_formula_read_through_another_formula_is_followed()
    {
        var fields = new List<AppField>
        {
            Plain(14),
            FormulaField(30, "ToNumber([var_5|Tax]) * [fid_14|Quantity]"),
            FormulaField(32, "[fid_30|Taxed] + 1"),
        };

        NewProjector(Repo()).GetFormulaDependencies(fields, [32]).Should().BeEquivalentTo(new long[] { 32, 30, 14 });
    }

    [Fact]
    public void Without_a_variable_repository_a_variable_formula_is_unknown_never_empty()
    {
        var fields = new List<AppField> { Plain(14), FormulaField(30, "ToNumber([var_5|Tax]) * [fid_14|Quantity]") };

        NewProjector(null).GetFormulaDependencies(fields, [30]).Should().BeNull();
    }

    [Fact]
    public void When_the_variables_cannot_be_read_a_variable_formula_is_unknown_never_empty()
    {
        var repo = Substitute.For<IAppVariableRepository>();
        repo.ListAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<AppVariable>>(new InvalidOperationException("boom")));
        var fields = new List<AppField> { Plain(14), FormulaField(30, "ToNumber([var_5|Tax]) * [fid_14|Quantity]") };

        NewProjector(repo).GetFormulaDependencies(fields, [30]).Should().BeNull();
    }

    [Fact]
    public void A_formula_naming_a_variable_that_no_longer_exists_does_not_compile_so_it_is_unknown()
    {
        var fields = new List<AppField> { Plain(14), FormulaField(30, "ToNumber([var_99|Gone]) * [fid_14|Quantity]") };

        NewProjector(Repo()).GetFormulaDependencies(fields, [30]).Should().BeNull();
    }

    [Fact]
    public void A_table_whose_formulas_use_no_variable_never_asks_for_them()
    {
        var repo = Repo();
        var fields = new List<AppField> { Plain(14), FormulaField(30, "[fid_14|Quantity] * 2") };

        NewProjector(repo).GetFormulaDependencies(fields, [30]).Should().BeEquivalentTo(new long[] { 30, 14 });

        repo.DidNotReceive().ListAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void The_variables_are_read_once_per_call_however_many_formulas_name_one()
    {
        var repo = Repo();
        var fields = new List<AppField>
        {
            Plain(14),
            FormulaField(30, "ToNumber([var_5|Tax]) * [fid_14|Quantity]"),
            FormulaField(33, "ToNumber([var_6|Rate]) + [fid_30|Taxed]"),
        };

        NewProjector(repo).GetFormulaDependencies(fields, [33, 30]).Should().BeEquivalentTo(new long[] { 33, 30, 14 });

        repo.Received(1).ListAsync(AppId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Report_pruning_keeps_the_inputs_of_a_report_formula_that_reads_a_variable()
    {
        // The regression: the report aggregates formula 30; pruning used to keep only fid 30 and drop the Quantity input, so the formula
        // evaluated on a row without it and returned a wrong value.
        var fields = new List<AppField> { Plain(14), Plain(15), FormulaField(30, "ToNumber([var_5|Tax]) * [fid_14|Quantity]") };
        var projector = NewProjector(Repo());

        var used = ReportFieldPruning.UsedFids(fields, [], null, [new SummaryAggregation { FieldId = 30 }], null, projector);

        used.Should().NotBeNull();
        used.Should().Contain(14L).And.Contain(30L).And.NotContain(15L);
    }

    [Fact]
    public void Report_pruning_keeps_every_field_when_a_formula_cannot_be_compiled()
    {
        var fields = new List<AppField> { Plain(14), Plain(15), FormulaField(30, "ToNumber([var_5|Tax]) * [fid_14|Quantity]") };

        // No variable repository: the formula cannot be bound, so its reads are unknown and the caller must use every field.
        ReportFieldPruning.UsedFids(fields, [], null, [new SummaryAggregation { FieldId = 30 }], null, NewProjector(null)).Should().BeNull();
    }
}
