using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Relationships;

/// <summary>The reference picker lists Name / Region / Date of Birth; a column the role may not see (Field access = None) keeps its header
/// but is never read, searched or shown.</summary>
public class PickerFieldAccessTests
{
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly AppTable _parent = new()
    {
        Id = 10, PublicId = Guid.NewGuid(), Name = "Clients",
        DefaultRecordPickerField1Id = 101, DefaultRecordPickerField2Id = 102, DefaultRecordPickerField3Id = 103,
    };
    private readonly Relationship _rel = new() { Id = 1, PublicId = Guid.NewGuid(), ParentTableId = 10, ChildTableId = 20, ReferenceFieldId = 205 };
    private readonly List<AppField> _parentFields =
    [
        new() { Id = 101, Fid = 6, Name = "Name", TypeCode = "Text", IsReportable = true },
        new() { Id = 102, Fid = 7, Name = "Region", TypeCode = "Text", IsReportable = true },
        new() { Id = 103, Fid = 8, Name = "Date of Birth", TypeCode = "Date", IsReportable = true },
    ];
    private IReadOnlyList<AppField>? _readLabelFields;

    private GetParentOptionsQueryHandler Sut()
    {
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var relRepo = Substitute.For<IRelationshipRepository>();
        relRepo.GetByPublicIdAsync(_rel.PublicId, Arg.Any<CancellationToken>()).Returns(_rel);
        tableRepo.GetByIdAsync(10, Arg.Any<CancellationToken>()).Returns(_parent);
        fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(_parentFields);
        fieldRepo.ListByTableAsync(20, Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        _recordRepo.SearchForReferenceAsync(default!, default!, default, default, default, default, default, default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                _readLabelFields = (IReadOnlyList<AppField>)call[1];
                // What the query returns for the columns it was asked to read, in order.
                var values = _readLabelFields.Select(f => f.Name switch { "Name" => "Carol", "Region" => "East", _ => "1992-11-02" }).ToList();
                return new List<ReferenceOption>
                {
                    new() { Id = "4", Value1 = values.ElementAtOrDefault(0), Value2 = values.ElementAtOrDefault(1), Value3 = values.ElementAtOrDefault(2) },
                };
            });
        return new GetParentOptionsQueryHandler(tableRepo, fieldRepo, relRepo, _recordRepo, Substitute.For<IRelationalProjector>(),
            Substitute.For<IFormulaProjector>(), Substitute.For<IQueryContext>(), enforcer: _enforcer);
    }

    private void Role(params int[] hiddenFids) =>
        _enforcer.GetTableAccessAsync(_parent, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext
        {
            Unrestricted = false, ViewScope = RecordScopes.AllRecords,
            VisibleFields = _parentFields.Where(f => !hiddenFids.Contains(f.Fid!.Value)).ToList(),
        });

    [Fact]
    public async Task Hidden_column_is_not_read_and_comes_back_blank_in_its_own_slot()
    {
        Role(hiddenFids: 8); // Date of Birth = None
        var result = await Sut().HandleAsync(_rel.PublicId, null, 50);

        result.Headers.Should().Equal("Name", "Region", "Date of Birth");
        _readLabelFields!.Select(f => f.Name).Should().Equal("Name", "Region");
        var option = result.Options.Single();
        option.Value1.Should().Be("Carol");
        option.Value2.Should().Be("East");
        option.Value3.Should().BeNull();
    }

    [Fact]
    public async Task Hidden_middle_column_keeps_the_others_in_place()
    {
        Role(hiddenFids: 7); // Region = None
        var option = (await Sut().HandleAsync(_rel.PublicId, null, 50)).Options.Single();
        option.Value1.Should().Be("Carol");
        option.Value2.Should().BeNull();
        option.Value3.Should().Be("1992-11-02");
    }

    [Fact]
    public async Task Unrestricted_role_sees_every_column()
    {
        _enforcer.GetTableAccessAsync(_parent, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = true });
        var option = (await Sut().HandleAsync(_rel.PublicId, null, 50)).Options.Single();
        option.Value3.Should().Be("1992-11-02");
    }
}
