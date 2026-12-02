using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.FieldReferences.Extractors;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Relationships;

/// <summary>Calculated References outside the single-record save: records written in bulk (imports, mass update, Power Flows)
/// are worked out again afterwards, and the fields a reference formula reads show in Usage.</summary>
public class CalculatedReferenceGapTests
{
    private const long ParentTableId = 100;
    private const int ReferenceFid = 8;

    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IMessagePublisher _publisher = Substitute.For<IMessagePublisher>();
    private readonly FormulaEngine _engine = new();

    private readonly AppTable _child = new() { Id = 77, AppId = 10, PublicId = Guid.NewGuid(), Name = "Child" };
    private readonly AppTable _parent = new() { Id = ParentTableId, AppId = 10, PublicId = Guid.NewGuid(), Name = "Parent", KeyFieldId = 501 };
    private IReadOnlyDictionary<long, long?>? _set;

    private static string ReferenceSettingsJson(string? expression) => JsonSerializer.Serialize(new ReferenceSettings
    {
        ParentTableId = ParentTableId, RelationshipId = 5, FormulaExpression = expression, FormulaResultType = expression is null ? null : "Text",
    });

    private static List<AppField> ChildFields(string? expression) =>
    [
        new() { Id = 100, Fid = 10, AppTableId = 77, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_10" },
        new() { Id = 120, Fid = 12, AppTableId = 77, Name = "Notes", TypeCode = "Text", PhysicalColumnName = "f_12" },
        new() { Id = 80, Fid = ReferenceFid, AppTableId = 77, Name = "Related Parent", TypeCode = "Reference", PhysicalColumnName = "f_8", Settings = ReferenceSettingsJson(expression), IsSearchable = true },
    ];

    public CalculatedReferenceGapTests()
    {
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parent);
        _tableRepo.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        _relRepo.GetByIdAsync(5, Arg.Any<CancellationToken>()).Returns(new Relationship { Id = 5, ParentTableId = ParentTableId, ChildTableId = 77 });
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>())
            .Returns(new List<AppField> { new() { Id = 501, Fid = 20, Name = "Key", TypeCode = "Text", PhysicalColumnName = "f_20" } });
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_20", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(ci => new Dictionary<object, long> { ["A"] = 1000, ["B"] = 2000 }
                .Where(kv => ci.Arg<IReadOnlyCollection<object>>().Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value));
        _recordRepo.SetReferenceColumnAsync(_child, Arg.Any<AppField>(), Arg.Any<IReadOnlyDictionary<long, long?>>(), Arg.Any<CancellationToken>())
            .Returns(ci => { _set = ci.Arg<IReadOnlyDictionary<long, long?>>(); return _set.Count; });
    }

    private void StoredRows(params (long Id, string? Code)[] rows) =>
        _recordRepo.GetRowsByIdsAsync(_child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(rows.ToDictionary(r => r.Id, r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = r.Id, ["f_10"] = r.Code }));

    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();

    private Task<int> Recalculate(List<AppField> fields, IReadOnlyCollection<long> ids, IReadOnlyCollection<long>? written) =>
        CalculatedReferenceResolver.RecalculateRecordsAsync(_child, fields, ids, written, _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine,
            _publisher, _queryContext, CancellationToken.None);

    // ── Bulk writes: worked out again after the write ──

    [Fact]
    public async Task NewRecords_FromABulkWrite_GetTheParentTheirFormulaReturns()
    {
        StoredRows((1, "A"), (2, "B"), (3, "nobody"));

        var changed = await Recalculate(ChildFields("[fid_10|Code]"), [1, 2, 3], null);

        changed.Should().Be(3);
        _set.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 1000, [2] = 2000, [3] = null });
    }

    [Fact]
    public async Task AnUpdate_OfAFieldTheFormulaReads_IsWorkedOutAgain()
    {
        StoredRows((1, "B"));

        await Recalculate(ChildFields("[fid_10|Code]"), [1], [10]);

        _set.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 2000 });
    }

    [Fact]
    public async Task AnUpdate_OfAnUnrelatedField_LeavesTheParentAlone()
    {
        StoredRows((1, "B"));

        var changed = await Recalculate(ChildFields("[fid_10|Code]"), [1], [12]);

        changed.Should().Be(0);
        await _recordRepo.DidNotReceive().GetRowsByIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AValueWrittenStraightIntoTheCalculatedReference_IsReplacedByTheFormula()
    {
        StoredRows((1, "A"));

        await Recalculate(ChildFields("[fid_10|Code]"), [1], [ReferenceFid]);   // e.g. a mass update that set the reference itself

        _set.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 1000 });
    }

    [Fact]
    public async Task ATableWithoutACalculatedReference_IsNotTouched()
    {
        var changed = await Recalculate(ChildFields(null), [1, 2], null);

        changed.Should().Be(0);
        await _recordRepo.DidNotReceive().GetRowsByIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
        await _recordRepo.DidNotReceive().SetReferenceColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<IReadOnlyDictionary<long, long?>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoRecords_DoesNothing()
    {
        var changed = await Recalculate(ChildFields("[fid_10|Code]"), [], null);

        changed.Should().Be(0);
    }

    [Fact]
    public async Task WhenParentsChanged_TheFieldIsSentToTheSearchIndexAgain()
    {
        StoredRows((1, "A"));

        await Recalculate(ChildFields("[fid_10|Code]"), [1], null);

        _publisher.ReceivedCalls().Should().NotBeEmpty();
    }

    [Fact]
    public async Task TheRecalculatorService_SkipsTablesWithoutACalculatedReference()
    {
        var service = new CalculatedReferenceRecalculator(_tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine);

        var changed = await service.RecalculateAsync(_child, ChildFields(null), [1], null);

        changed.Should().Be(0);
        await _tableRepo.DidNotReceive().ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    // ── Usage ──

    [Fact]
    public async Task Usage_ListsTheFieldsACalculatedReferencesFormulaReads()
    {
        var fields = ChildFields("[fid_10|Code] & [fid_12|Notes]");
        var reference = fields.Single(f => f.Fid == ReferenceFid);
        var collector = new FieldReferenceCollector(FieldReferenceSourceTypes.Field, reference.Id, 77);

        await FieldSettingsReferenceExtractor.ExtractAsync(reference, new TableFieldIndex(77, fields), new NoTables(), _engine, collector);

        collector.Rows.Where(r => r.Usage == FieldReferenceUsages.Formula).Select(r => r.TargetFieldId)
            .Should().BeEquivalentTo(new long[] { 100, 120 });
    }

    [Fact]
    public async Task Usage_ANormalReference_ListsNoFormulaFields()
    {
        var fields = ChildFields(null);
        var reference = fields.Single(f => f.Fid == ReferenceFid);
        var collector = new FieldReferenceCollector(FieldReferenceSourceTypes.Field, reference.Id, 77);

        await FieldSettingsReferenceExtractor.ExtractAsync(reference, new TableFieldIndex(77, fields), new NoTables(), _engine, collector);

        collector.Rows.Should().NotContain(r => r.Usage == FieldReferenceUsages.Formula);
    }

    private sealed class NoTables : IFieldIndexProvider
    {
        public Task<TableFieldIndex?> GetByIdAsync(long tableId, CancellationToken ct = default) => Task.FromResult<TableFieldIndex?>(null);
        public Task<TableFieldIndex?> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default) => Task.FromResult<TableFieldIndex?>(null);
    }
}
