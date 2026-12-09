using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>Which relationships and parent fields a field may look up when it changes type to Lookup (same type only).</summary>
public class LookupTargetSourcesTests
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

    private static readonly AppField TextField = new() { Id = 110, AppTableId = Child.Id, Fid = 10, Name = "notes", TypeCode = "Text" };
    private static readonly AppField NumberField = new() { Id = 111, AppTableId = Child.Id, Fid = 11, Name = "qty", TypeCode = "Number" };
    private static readonly AppField LinkedReference = new() { Id = 120, AppTableId = Child.Id, Fid = 20, Name = "dept", TypeCode = "Reference" };

    private static readonly AppField[] ParentFields =
    [
        new() { Id = 206, AppTableId = Parent.Id, Fid = 6, Name = "name", TypeCode = "Text" },
        new() { Id = 207, AppTableId = Parent.Id, Fid = 7, Name = "about", TypeCode = "TextMultiLine" },
        new() { Id = 208, AppTableId = Parent.Id, Fid = 8, Name = "budget", TypeCode = "Number" },
        new() { Id = 209, AppTableId = Parent.Id, Fid = 9, Name = "old", TypeCode = "Text", IsDeleted = true },
        new() { Id = 210, AppTableId = Parent.Id, Fid = 10, Name = "staff", TypeCode = "ReportLink" },
    ];

    public LookupTargetSourcesTests()
    {
        _tables.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);
        _rels.ListByChildTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _fields.ListByTableAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(ParentFields);
        ChildFields(TextField, NumberField, LinkedReference);
    }

    private void ChildFields(params AppField[] fields) =>
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(fields);

    private void ChildOf(params Relationship[] rels) =>
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(rels);

    private Task<IReadOnlyList<PowerBase.Application.Relationships.Queries.LookupReferenceOption>> List(AppField field) =>
        LookupTargetSources.ListAsync(Child, field, _rels, _tables, _fields, default);

    [Fact]
    public async Task TextField_GetsTheTextFamilyFieldsOfALinkedParent()
    {
        ChildOf(Rel);

        var options = await List(TextField);

        options.Should().ContainSingle();
        options[0].RelationshipPublicId.Should().Be(Rel.PublicId);
        options[0].ParentTableName.Should().Be("Departments");
        options[0].ValueFields.Select(v => v.Fid).Should().BeEquivalentTo([6, 7]);
    }

    [Fact]
    public async Task NumberField_GetsNumberFieldsOnly()
    {
        ChildOf(Rel);

        (await List(NumberField))[0].ValueFields.Select(v => v.Fid).Should().Equal(8);
    }

    [Fact]
    public async Task UnlinkedReference_IsSkipped()
    {
        ChildOf(Rel);
        ChildFields(TextField, new AppField { Id = 120, AppTableId = Child.Id, Fid = 20, Name = "dept", TypeCode = "Text" });

        (await List(TextField)).Should().BeEmpty();
    }

    [Fact]
    public async Task NoChildRelationship_GivesNothing()
    {
        (await List(TextField)).Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_AllowsLookup_WhenASameTypeParentFieldExists()
    {
        ChildOf(Rel);

        var c = await LookupTargetSources.ApplyAsync(FieldConversionConstraints.None, Child, TextField, _rels, _tables, _fields, default);

        c.CanBecomeLookup.Should().BeTrue();
        c.LookupBlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task Apply_GivesTheNoRelationshipReason()
    {
        var c = await LookupTargetSources.ApplyAsync(FieldConversionConstraints.None, Child, TextField, _rels, _tables, _fields, default);

        c.CanBecomeLookup.Should().BeFalse();
        c.LookupBlockedReason.Should().Be("This table isn't the child of a linked relationship, so there is nothing to look up.");
    }

    [Fact]
    public async Task Apply_GivesTheNoSameTypeFieldReason()
    {
        ChildOf(Rel);
        var dateField = new AppField { Id = 112, AppTableId = Child.Id, Fid = 12, Name = "when", TypeCode = "Date" };

        var c = await LookupTargetSources.ApplyAsync(FieldConversionConstraints.None, Child, dateField, _rels, _tables, _fields, default);

        c.CanBecomeLookup.Should().BeFalse();
        c.LookupBlockedReason.Should().Be("No field of the same type on a parent table to look up.");
    }

    [Fact]
    public async Task Apply_AParentTableThatIsGone_JustOffersNothing()
    {
        var orphan = new Relationship { Id = 51, PublicId = Guid.NewGuid(), ParentTableId = 99, ChildTableId = Child.Id, ReferenceFieldId = 120, ReferenceFid = 20 };
        ChildOf(orphan);
        _tables.GetByIdAsync(99, Arg.Any<CancellationToken>()).Returns<AppTable>(_ => throw new PowerBase.Domain.Exceptions.NotFoundException("Table", 99));

        var c = await LookupTargetSources.ApplyAsync(FieldConversionConstraints.None, Child, TextField, _rels, _tables, _fields, default);

        c.CanBecomeLookup.Should().BeFalse();
    }

    [Fact]
    public async Task Apply_SkipsTheWork_ForAKeyOrUniqueLockedField()
    {
        ChildOf(Rel);

        var key = await LookupTargetSources.ApplyAsync(new FieldConversionConstraints(IsRelationshipKey: true), Child, TextField, _rels, _tables, _fields, default);
        var locked = await LookupTargetSources.ApplyAsync(new FieldConversionConstraints(IsUniqueLocked: true), Child, TextField, _rels, _tables, _fields, default);

        key.CanBecomeLookup.Should().BeFalse();
        locked.CanBecomeLookup.Should().BeFalse();
        await _rels.DidNotReceiveWithAnyArgs().ListByChildTableAsync(default, default);
    }

    [Fact]
    public async Task Apply_StopsAtTheFirstSameTypeField()
    {
        ChildOf(Rel);

        await LookupTargetSources.ApplyAsync(FieldConversionConstraints.None, Child, TextField, _rels, _tables, _fields, default);

        // Only one parent table is read and the field list is not walked for a second relationship.
        await _tables.Received(1).GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Apply_LeavesRelationshipFieldsAlone()
    {
        var reference = new FieldConversionConstraints(Role: RelationshipRole.Reference);

        var c = await LookupTargetSources.ApplyAsync(reference, Child, LinkedReference, _rels, _tables, _fields, default);

        c.Should().Be(reference);
        await _rels.DidNotReceiveWithAnyArgs().ListByChildTableAsync(default, default);
    }
}
