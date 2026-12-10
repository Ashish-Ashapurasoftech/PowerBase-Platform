using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records.Queries.ListRecords;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Relationships;

/// <summary>The child records shown under a parent record (the embedded child grid, a Report Link's "related" view): none when the
/// relationship's reference field was converted to Text and merely holds "8" — a parent row 8 exists, but nothing links to it.</summary>
public class GetChildRecordsForParentQueryHandlerTests
{
    private const long ParentTableId = 10, ChildTableId = 20;
    private static readonly Guid RelPublicId = Guid.NewGuid();

    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();

    private GetChildRecordsForParentQueryHandler NewHandler()
    {
        _relRepo.GetByPublicIdAsync(RelPublicId, Arg.Any<CancellationToken>()).Returns(new Relationship
        {
            Id = 1, PublicId = RelPublicId, ParentTableId = ParentTableId, ChildTableId = ChildTableId, ReferenceFieldId = 41, ReferenceFid = 8,
        });
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = ParentTableId, PublicId = Guid.NewGuid(), Name = "Department" });
        _tableRepo.GetByIdAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = ChildTableId, PublicId = Guid.NewGuid(), Name = "Employee" });
        _fieldRepo.ListByTableAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<AppField>)
            [new AppField { Id = 41, Fid = 8, Name = "Related Department", TypeCode = "Text", AppTableId = ChildTableId }]);
        var list = new ListRecordsQueryHandler(_tableRepo, _fieldRepo, _recordRepo, Substitute.For<IRolePermissionEnforcer>(),
            Substitute.For<IUserRepository>(), Substitute.For<IFormulaProjector>(), Substitute.For<IRelationalProjector>());
        return new GetChildRecordsForParentQueryHandler(_relRepo, _tableRepo, _fieldRepo, _recordRepo, list);
    }

    [Fact]
    public async Task Handle_WhenReferenceIsUnlinked_ReturnsNoChildren_WithoutListingTheTable()
    {
        var result = await NewHandler().HandleAsync(RelPublicId, "8");

        result.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(0);
        _recordRepo.ReceivedCalls().Should().BeEmpty();
    }
}
