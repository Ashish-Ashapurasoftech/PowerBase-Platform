using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.AddLookupFields;
using PowerBase.Application.Relationships.Commands.UpdateLookupSource;
using PowerBase.Application.Relationships.Commands.UpdateReferenceFilter;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Relationships;

/// <summary>The commands that build on a relationship's reference field refuse when it is unlinked — converted to Text, Number, ...
/// and holding plain data ("8"; a parent row 8 exists, but nothing links to it). Employee (child) → Department (parent).</summary>
public class UnlinkedRelationshipCommandTests
{
    private const long ParentTableId = 10, ChildTableId = 20;
    private static readonly Guid RelPublicId = Guid.NewGuid();

    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();

    private static readonly AppTable Parent = new() { Id = ParentTableId, PublicId = Guid.NewGuid(), Name = "Department" };
    private static readonly AppTable Child = new() { Id = ChildTableId, PublicId = Guid.NewGuid(), Name = "Employee" };
    private static readonly AppField DeptName = new() { Id = 30, Fid = 6, Name = "Name", TypeCode = "Text", AppTableId = ParentTableId };
    private static readonly AppField TextReference = new() { Id = 41, Fid = 8, Name = "Related Department", TypeCode = "Text", AppTableId = ChildTableId };
    private static readonly AppField Lookup = new()
    {
        Id = 42, Fid = 9, Name = "Dept Name", TypeCode = "Lookup", AppTableId = ChildTableId, PublicId = Guid.NewGuid(),
        Settings = """{"relationshipId":1,"referenceFid":8,"sourceTableId":10,"sourceFid":6,"sourceTypeCode":"Text"}""",
    };

    public UnlinkedRelationshipCommandTests()
    {
        _relRepo.GetByPublicIdAsync(RelPublicId, Arg.Any<CancellationToken>()).Returns(new Relationship
        {
            Id = 1, PublicId = RelPublicId, ParentTableId = ParentTableId, ChildTableId = ChildTableId, ReferenceFieldId = TextReference.Id, ReferenceFid = 8,
        });
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(Parent);
        _tableRepo.GetByIdAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(Child);
        _tableRepo.GetByPublicIdAsync(Child.PublicId, Arg.Any<CancellationToken>()).Returns(Child);
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<AppField>)[DeptName]);
        _fieldRepo.ListByTableAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<AppField>)[TextReference, Lookup]);
        _fieldRepo.GetByPublicIdAsync(Lookup.PublicId, Arg.Any<CancellationToken>()).Returns(Lookup);
    }

    private static async Task ShouldRefuse(Func<Task> act) =>
        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Values.SelectMany(m => m)
            .Should().Contain("This relationship's reference field doesn't link (its type doesn't fit the parent's key).");

    [Fact]
    public async Task UpdateReferenceFilter_WhenReferenceIsUnlinked_Refuses() =>
        await ShouldRefuse(() => new UpdateReferenceFilterCommandHandler(_relRepo, _tableRepo, _fieldRepo,
                new RelationshipQueriesHandler(_appRepo, _tableRepo, _fieldRepo, _relRepo), _auditRepo)
            .HandleAsync(new UpdateReferenceFilterCommand(RelPublicId, [])));

    [Fact]
    public async Task UpdateLookupSource_WhenReferenceIsUnlinked_Refuses() =>
        await ShouldRefuse(() => new UpdateLookupSourceCommandHandler(_relRepo, _tableRepo, _fieldRepo,
                new FieldVersionService(Substitute.For<IFieldVersionRepository>(), Substitute.For<IQueryContext>()),
                Substitute.For<ITenantUnitOfWork>(), _auditRepo)
            .HandleAsync(new UpdateLookupSourceCommand(Child.PublicId, Lookup.PublicId, RelPublicId, 6)));

    [Fact]
    public async Task AddLookupFields_WhenReferenceIsUnlinked_Refuses() =>
        await ShouldRefuse(() => new AddLookupFieldsCommandHandler(_relRepo, _tableRepo, _fieldRepo,
                new RelationshipFieldFactory(_fieldRepo, Substitute.For<IFieldTypeRepository>(), Substitute.For<ISchemaEngineService>(),
                    Substitute.For<IFormRepository>(), Substitute.For<IQueryContext>(), Substitute.For<IFieldNameResolver>()),
                new RelationshipQueriesHandler(_appRepo, _tableRepo, _fieldRepo, _relRepo), _auditRepo)
            .HandleAsync(new AddLookupFieldsCommand(RelPublicId, [new AddLookupSpec(6, "Dept Name 2")])));
}
