using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Common;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using Xunit;

namespace PowerBase.UnitTests.Fields;

/// <summary>Changing a parent's key is refused while a unique formula on a child reads the Reference (it sees that key).</summary>
public class UniqueFormulaKeyGuardTests
{
    private const long Parent = 40, Child = 41;
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();
    private readonly Relationship _rel = new() { Id = 1, ParentTableId = Parent, ChildTableId = Child, ReferenceFid = 7 };

    private static AppField F(int fid, string type, string name, string? settings = null, bool unique = false) =>
        new() { Id = Child * 1000 + fid, AppTableId = Child, Fid = fid, TypeCode = type, Name = name, Settings = settings, IsUnique = unique };

    private void ChildFields(string expression, bool unique) =>
        _fields.ListByTableAsync(Child, Arg.Any<CancellationToken>()).Returns(new List<AppField>
        {
            F(6, "Text", "Start"),
            F(7, "Reference", "Related Client", JsonSerializer.Serialize(new { ParentTableId = Parent })),
            F(20, "Formula", "Session ID", JsonSerializer.Serialize(new { Expression = expression, ResultType = "Text" }), unique),
        });

    [Fact]
    public async Task Unique_formula_reading_the_reference_refuses_the_key_change()
    {
        ChildFields("[Start] & \"/\" & [Related Client]", unique: true);
        var act = () => UniqueFormulaKeyGuard.EnsureKeyChangeAllowedAsync([_rel], _fields, "fieldFid", default);
        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors["fieldFid"].Single()
            .Should().Contain("Session ID").And.Contain("Related Client");
    }

    [Fact]
    public async Task Formula_not_unique_or_not_reading_the_reference_allows_it()
    {
        ChildFields("[Start] & \"/\" & [Related Client]", unique: false);
        await UniqueFormulaKeyGuard.EnsureKeyChangeAllowedAsync([_rel], _fields, "fieldFid", default);

        ChildFields("[Start] & \"/x\"", unique: true);
        await UniqueFormulaKeyGuard.EnsureKeyChangeAllowedAsync([_rel], _fields, "fieldFid", default);
    }
}
