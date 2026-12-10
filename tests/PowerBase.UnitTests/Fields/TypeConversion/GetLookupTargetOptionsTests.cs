using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>GET …/change-type/lookup-target-options: the Reference field / Value field pickers of Change Type → Lookup.</summary>
public class GetLookupTargetOptionsTests
{
    private readonly IRelationshipRepository _rels = Substitute.For<IRelationshipRepository>();
    private readonly IAppTableRepository _tables = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();

    private static readonly AppTable Child = new() { Id = 1, AppId = 7, Name = "Employees", PublicId = Guid.NewGuid() };
    private static readonly AppTable Parent = new() { Id = 2, AppId = 7, Name = "Departments", PublicId = Guid.NewGuid() };
    private static readonly Relationship Rel = new()
    {
        Id = 50, PublicId = Guid.NewGuid(), ParentTableId = Parent.Id, ChildTableId = Child.Id, ReferenceFieldId = 120, ReferenceFid = 20,
    };
    private static readonly AppField TextField = new() { Id = 110, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 10, Name = "notes", TypeCode = "Text" };
    private static readonly AppField Reference = new() { Id = 120, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 20, Name = "dept", TypeCode = "Reference" };

    public GetLookupTargetOptionsTests()
    {
        _tables.GetByPublicIdAsync(Child.PublicId, Arg.Any<CancellationToken>()).Returns(Child);
        _tables.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);
        _fields.GetByPublicIdAsync(TextField.PublicId, Arg.Any<CancellationToken>()).Returns(TextField);
        _fields.GetByPublicIdAsync(Reference.PublicId, Arg.Any<CancellationToken>()).Returns(Reference);
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { TextField, Reference });
        _fields.ListByTableAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AppField { Id = 206, AppTableId = Parent.Id, Fid = 6, Name = "name", TypeCode = "Text" },
            new AppField { Id = 208, AppTableId = Parent.Id, Fid = 8, Name = "budget", TypeCode = "Number" },
        });
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { Rel });
    }

    private GetLookupTargetOptionsQueryHandler Handler() => new(_rels, _tables, _fields);

    [Fact]
    public async Task ReturnsTheLinkedRelationships_WithSameTypeValueFields()
    {
        var dto = await Handler().HandleAsync(Child.PublicId, TextField.PublicId);

        dto.FieldValueTypeCode.Should().Be("Text");
        dto.References.Should().ContainSingle();
        dto.References[0].RelationshipPublicId.Should().Be(Rel.PublicId);
        dto.References[0].ValueFields.Select(v => v.Fid).Should().Equal(6);
    }

    [Fact]
    public async Task ARelationshipField_GetsNoOptions()
    {
        var dto = await Handler().HandleAsync(Child.PublicId, Reference.PublicId);

        dto.References.Should().BeEmpty();
    }

    [Fact]
    public async Task AFieldOfAnotherTable_IsNotFound()
    {
        var other = new AppField { Id = 999, PublicId = Guid.NewGuid(), AppTableId = 77, Fid = 3, Name = "x", TypeCode = "Text" };
        _fields.GetByPublicIdAsync(other.PublicId, Arg.Any<CancellationToken>()).Returns(other);

        await FluentActions.Awaiting(() => Handler().HandleAsync(Child.PublicId, other.PublicId))
            .Should().ThrowAsync<NotFoundException>();
    }
}
