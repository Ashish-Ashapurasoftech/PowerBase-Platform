using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Formulas;

/// <summary>A formula built on a field the user may not see (Field access = None) is blank for them — an Age from a hidden DOB.</summary>
public class PermissionAwareFormulaProjectorTests
{
    private const long TableId = 1;
    private const int NameFid = 6, DobFid = 7, AgeFid = 8, ShoutFid = 9;

    private readonly IFormulaProjector _inner = Substitute.For<IFormulaProjector>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly AppTable _table = new() { Id = TableId, AppId = 1 };
    private readonly List<AppField> _fields;
    private static readonly IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows = [new Dictionary<string, object?> { ["Id"] = 1L }];

    public PermissionAwareFormulaProjectorTests()
    {
        _fields =
        [
            Field(NameFid, "Name", "Text"),
            Field(DobFid, "DOB", "Date"),
            Field(AgeFid, "Age", "Formula_Numeric"),
            Field(ShoutFid, "Shout", "Formula_Text"),
        ];
        _fieldRepo.ListByTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(_fields);
        _inner.Project(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>?>(), Arg.Any<AppTable?>())
            .Returns([new Dictionary<long, object?> { [AgeFid] = 30, [ShoutFid] = "HELLO" }]);
        _inner.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IEnumerable<long>>(f => f.Single() == AgeFid)).Returns(new HashSet<long> { AgeFid, DobFid });
        _inner.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IEnumerable<long>>(f => f.Single() == ShoutFid)).Returns(new HashSet<long> { ShoutFid, NameFid });
    }

    private static AppField Field(int fid, string name, string type) =>
        new() { Id = fid, Fid = fid, AppTableId = TableId, Name = name, TypeCode = type, Settings = type.StartsWith("Formula") ? JsonSerializer.Serialize(new { expression = "x" }) : null };

    private IReadOnlyList<IReadOnlyDictionary<long, object?>> Run() =>
        new PermissionAwareFormulaProjector(_inner, _enforcer, _fieldRepo, _queryContext).Project(_fields, Rows, null, _table);

    private void Visible(params int[] hidden) =>
        _enforcer.GetTableAccessAsync(_table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext
        {
            Unrestricted = false, ViewScope = RecordScopes.AllRecords,
            VisibleFields = _fields.Where(f => !hidden.Contains(f.Fid!.Value)).ToList(),
        });

    [Fact]
    public void Formula_on_a_hidden_field_is_blank_other_formulas_stay()
    {
        Visible(hidden: DobFid);
        var computed = Run();
        computed[0][AgeFid].Should().BeNull();
        computed[0][ShoutFid].Should().Be("HELLO");
    }

    [Fact]
    public void Nothing_hidden_changes_nothing()
    {
        Visible();
        Run()[0][AgeFid].Should().Be(30);
    }

    [Fact]
    public void Dependencies_that_cannot_be_listed_are_treated_as_dependent()
    {
        Visible(hidden: DobFid);
        _inner.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IEnumerable<long>>(f => f.Single() == ShoutFid)).Returns((IReadOnlySet<long>?)null);
        var computed = Run();
        computed[0][ShoutFid].Should().BeNull();
    }

    [Fact]
    public void Unrestricted_access_and_super_admin_see_every_formula()
    {
        _enforcer.GetTableAccessAsync(_table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext { Unrestricted = true });
        Run()[0][AgeFid].Should().Be(30);

        Visible(hidden: DobFid);
        _queryContext.IsSuperAdmin.Returns(true);
        Run()[0][AgeFid].Should().Be(30);
    }
}
