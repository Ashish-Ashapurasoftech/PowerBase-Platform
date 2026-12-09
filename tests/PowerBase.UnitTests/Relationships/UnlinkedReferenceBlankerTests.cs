using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Relationships;
using PowerBase.Application.Search;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Relationships;

public class UnlinkedReferenceBlankerTests
{
    private const long ParentId = 5;
    private const long ChildId = 20;

    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IFieldTypeRepository _fieldTypes = Substitute.For<IFieldTypeRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();
    private readonly IFieldColumnConversionService _columns = Substitute.For<IFieldColumnConversionService>();
    private readonly IFieldSearchRefresher _search = Substitute.For<IFieldSearchRefresher>();

    public UnlinkedReferenceBlankerTests()
    {
        _tableRepo.GetByIdAsync(ChildId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = ChildId, Name = "Employee" });
        _fieldTypes.GetByCodeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new FieldType { Id = 7, Code = ci.Arg<string>(), SqlDataType = "NVARCHAR(MAX)" });
        _columns.ConvertAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(new ColumnConversionResult(1, 0, 1, []));
    }

    private static AppField F(int fid, string type, bool searchable = false, bool filterable = false) =>
        new() { Id = fid, Fid = fid, PublicId = Guid.NewGuid(), Name = $"C_{fid}", Label = $"F{fid}", TypeCode = type, IsSearchable = searchable, IsFilterable = filterable };

    private static Relationship Rel(int fid) =>
        new() { Id = fid, PublicId = Guid.NewGuid(), ParentTableId = ParentId, ChildTableId = ChildId, ReferenceFieldId = fid, ReferenceFid = fid };

    private Task<UnlinkedBlankResult> Run(params AppField[] fields)
    {
        _fieldRepo.ListByTableAsync(ChildId, Arg.Any<CancellationToken>()).Returns(fields.ToList());
        return UnlinkedReferenceBlanker.BlankForParentAsync(new AppTable { Id = ParentId }, fields.Select(f => Rel(f.Fid!.Value)).ToList(),
            _tableRepo, _fieldRepo, _fieldTypes, _schemaEngine, _columns, _search);
    }

    [Fact]
    public async Task Refreshes_search_only_for_blanked_indexed_fields()
    {
        var searchable = F(1, "Text", searchable: true);
        var plain = F(2, "Text");
        var linked = F(3, "Reference", searchable: true);

        var result = await Run(searchable, plain, linked);

        result.Blanked.Should().BeEquivalentTo("F1", "F2");
        await _search.Received(1).RefreshAsync(Arg.Any<AppTable>(), 1, "Text", null, Arg.Any<CancellationToken>());
        await _search.ReceivedWithAnyArgs(1).RefreshAsync(default!, default, default!, default, default);
    }

    [Fact]
    public async Task Skips_report_link_and_formula_unlinked_fields()
    {
        var result = await Run(F(1, "ReportLink", searchable: true), F(2, "Formula_Text", searchable: true));

        result.Blanked.Should().BeEmpty();
        result.Failed.Should().BeEmpty();
        await _columns.DidNotReceiveWithAnyArgs().ConvertAsync(default!, default!, default!, default!, default);
        await _search.DidNotReceiveWithAnyArgs().RefreshAsync(default!, default, default!, default, default);
    }

    [Fact]
    public async Task A_failing_field_is_recorded_and_the_others_still_blank()
    {
        var bad = F(1, "Text", searchable: true);
        var good = F(2, "Text", searchable: true);
        _columns.ConvertAsync(Arg.Any<AppTable>(), bad, Arg.Any<FieldTypeMetadata>(), Arg.Any<Func<object?, ConvertedValue>>(), Arg.Any<CancellationToken>())
            .Returns<Task<ColumnConversionResult>>(_ => throw new InvalidOperationException("boom"));

        var result = await Run(bad, good);

        result.Blanked.Should().BeEquivalentTo("F2");
        result.Failed.Should().ContainSingle().Which.FieldLabel.Should().Be("F1");
        await _search.Received(1).RefreshAsync(Arg.Any<AppTable>(), 2, "Text", null, Arg.Any<CancellationToken>());
        await _search.DidNotReceive().RefreshAsync(Arg.Any<AppTable>(), 1, Arg.Any<string>(), Arg.Any<SlotRef?>(), Arg.Any<CancellationToken>());
    }
}
