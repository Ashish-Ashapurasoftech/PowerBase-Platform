using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Fields.Common;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Fields;

/// <summary>
/// "Must be unique" on a Formula field (PLAN_Formula_Field_Unique.md item 1): accepted only where stored columns exist and only for a formula
/// of the record's own fields; "Check existing entries" works the formula out for every record and refuses repeats.
/// </summary>
public class UniqueFormulaGuardTests
{
    private const long TableId = 21, AppId = 5;
    private readonly IRecordRepository _records = Substitute.For<IRecordRepository>();
    private readonly IAppRepository _apps = Substitute.For<IAppRepository>();
    private readonly IQueryContext _context = Substitute.For<IQueryContext>();
    private readonly IComputeSettings _compute = Substitute.For<IComputeSettings>();
    private readonly IMaterializedFieldState _state = Substitute.For<IMaterializedFieldState>();
    private readonly AppTable _table = new() { Id = TableId, AppId = AppId, Name = "Employees" };

    public UniqueFormulaGuardTests()
    {
        _context.TenantId.Returns(45);
        _compute.IsComputeEnabledAsync(45, Arg.Any<CancellationToken>()).Returns(true);
        _apps.GetByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(new App { Id = AppId, IsEncrypted = false });
    }

    private UniqueFormulaGuard Sut() => new(_records, _apps, _context, _compute, _state);

    private static AppField F(int fid, string type, string name, string? settings = null) => new()
    {
        Id = TableId * 1000 + fid, AppTableId = TableId, Fid = fid, TypeCode = type, Name = name, Label = name, Settings = settings,
        PhysicalColumnName = type.StartsWith("Formula") || type is "Lookup" or "Summary" ? null : $"f_{fid}",
    };

    private static string Expr(string expression) => System.Text.Json.JsonSerializer.Serialize(new { Expression = expression });

    private static readonly AppField First = F(9, "Text", "First");
    private static readonly AppField Last = F(10, "Text", "Last");

    private static AppField FullName() { var f = F(13, "Formula_Text", "Full name", Expr("[First] & \" \" & [Last]")); f.IsUnique = true; return f; }

    private void ArrangeRows(params (string First, string Last)[] people)
    {
        var rows = people.Select((p, i) => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["Id"] = (long)(i + 1), ["CreatedOn"] = DateTime.UtcNow, ["CreatedBy"] = 1L, ["ModifiedOn"] = DateTime.UtcNow, ["ModifiedBy"] = 1L,
            ["f_9"] = p.First, ["f_10"] = p.Last,
        }).ToList();
        _records.ReadRowsForFormulaAsync(_table, Arg.Any<IReadOnlyList<AppField>>(), 0, Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<ParentKeyRead>?>()).Returns(rows);
        _records.ReadRowsForFormulaAsync(_table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<long>(id => id > 0), Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<ParentKeyRead>?>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
    }

    private async Task<string> RefusedAsync(AppField formula, IReadOnlyList<AppField> fields, bool checkExisting)
    {
        var act = () => Sut().ValidateAsync(_table, formula, fields, formula.Label!, checkExisting);
        var ex = await act.Should().ThrowAsync<ValidationException>();
        return ex.Which.Errors["IsUnique"].Single();
    }

    [Fact]
    public async Task Compute_off_refuses_a_unique_formula()
    {
        _compute.IsComputeEnabledAsync(45, Arg.Any<CancellationToken>()).Returns(false);

        (await RefusedAsync(FullName(), [First, Last], checkExisting: false)).Should().Contain("stored columns (Compute) are off");
    }

    [Fact]
    public async Task A_formula_reading_a_summary_is_refused_with_the_reason()
    {
        var sum = F(11, "Summary", "Sum of Hours",
            System.Text.Json.JsonSerializer.Serialize(new { ChildTableId = 22, ReferenceFid = 6, Function = "Sum", TargetFid = 8, TargetTypeCode = "Number", ResultTypeCode = "Number" }));
        var doubled = F(14, "Formula_Number", "Double hours", Expr("[Sum of Hours] * 2"));
        doubled.IsUnique = true;

        (await RefusedAsync(doubled, [First, Last, sum], checkExisting: false)).Should().Contain("cannot be unique");
    }

    [Fact]
    public async Task Check_existing_refuses_repeated_values_and_names_them()
    {
        ArrangeRows(("Asha", "Patel"), ("Ravi", "Shah"), ("asha", "patel"));

        var message = await RefusedAsync(FullName(), [First, Last], checkExisting: true);

        message.Should().Contain("duplicate values already exist").And.Contain("'asha patel'");
    }

    [Fact]
    public async Task Check_existing_accepts_values_that_do_not_repeat()
    {
        ArrangeRows(("Asha", "Patel"), ("Ravi", "Shah"));

        await Sut().ValidateAsync(_table, FullName(), [First, Last], "Full name", checkExisting: true);
    }

    [Fact]
    public async Task Without_check_existing_repeats_are_kept_and_nothing_is_scanned()
    {
        await Sut().ValidateAsync(_table, FullName(), [First, Last], "Full name", checkExisting: false);

        await _records.DidNotReceiveWithAnyArgs().ReadRowsForFormulaAsync(default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task A_formula_of_encrypted_fields_can_be_unique()
    {
        // Decision Q6: the save and the scan decrypt the inputs, and the stored value is checked as for any other app.
        _apps.GetByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(new App { Id = AppId, IsEncrypted = true });

        await Sut().ValidateAsync(_table, FullName(), [First, Last], "Full name", checkExisting: false);
    }

    [Fact]
    public async Task Switch_on_asks_for_the_stored_column_to_be_built()
    {
        await Sut().SwitchOnAsync(21013, transaction: null);

        await _state.Received(1).SwitchOnForUniqueAsync(21013, null, Arg.Any<CancellationToken>());
    }
}
