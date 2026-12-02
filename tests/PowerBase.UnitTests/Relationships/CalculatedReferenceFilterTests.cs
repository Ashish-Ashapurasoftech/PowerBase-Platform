using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Relationships;

/// <summary>A calculated Reference's parent is judged by the Reference's dropdown filter, as a parent picked by hand is
/// (ReferenceWriteValidator): a parent the filter would not offer is not linked — the record gets no parent.</summary>
public class CalculatedReferenceFilterTests
{
    private const long ParentTableId = 100;
    private const int ReferenceFid = 8;

    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly FormulaEngine _engine = new();

    private readonly AppTable _child = new() { Id = 77, AppId = 10, PublicId = Guid.NewGuid(), Name = "Child" };
    private readonly AppTable _parent = new() { Id = ParentTableId, AppId = 10, PublicId = Guid.NewGuid(), Name = "Parent", KeyFieldId = 501 };

    private static ReferenceSettings Settings(bool withFilter) => new()
    {
        ParentTableId = ParentTableId, RelationshipId = 5, FormulaExpression = "[Code]", FormulaResultType = "Text",
        // "Region" on the child (fid 12) must equal the parent's "Region" (fid 21).
        FilterConditions = withFilter ? [new ReferenceFilterCondition { FormFid = 12, ParentFid = 21 }] : null,
    };

    private static List<AppField> ChildFields(bool withFilter) =>
    [
        new() { Id = 100, Fid = 10, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_10" },
        new() { Id = 120, Fid = 12, Name = "Region", TypeCode = "Text", PhysicalColumnName = "f_12" },
        new() { Id = 80, Fid = ReferenceFid, Name = "Related Parent", TypeCode = "Reference", PhysicalColumnName = "f_8",
            Settings = JsonSerializer.Serialize(Settings(withFilter)) },
    ];

    public CalculatedReferenceFilterTests()
    {
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parent);
        _tableRepo.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        _relRepo.GetByIdAsync(5, Arg.Any<CancellationToken>()).Returns(new Relationship { Id = 5, ParentTableId = ParentTableId, ChildTableId = 77 });
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField>
        {
            new() { Id = 501, Fid = 20, Name = "Key", TypeCode = "Text", PhysicalColumnName = "f_20" },
            new() { Id = 521, Fid = 21, Name = "Region", TypeCode = "Text", PhysicalColumnName = "f_21" },
        });
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_20", Arg.Is<IReadOnlyCollection<object>>(v => v.Contains("A1")), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { ["A1"] = 42 });
    }

    private void FilterAllows(bool allowed) =>
        _recordRepo.MatchesReferenceFilterAsync(_parent, 42, Arg.Any<IReadOnlyList<ReferenceFilterClause>>(), Arg.Any<CancellationToken>())
            .Returns(allowed);

    private Task<Dictionary<long, object?>> Resolve(bool withFilter, Dictionary<long, object?> values) =>
        CalculatedReferenceResolver.ResolveAsync(_child, ChildFields(withFilter), values, null,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

    [Fact]
    public async Task Resolve_ParentTheFilterRejects_GetsNoParent()
    {
        FilterAllows(false);

        var result = await Resolve(withFilter: true, new() { [10] = "A1", [12] = "North" });

        result[ReferenceFid].Should().BeNull();
    }

    [Fact]
    public async Task Resolve_ParentTheFilterAllows_IsLinked()
    {
        FilterAllows(true);

        var result = await Resolve(withFilter: true, new() { [10] = "A1", [12] = "North" });

        result[ReferenceFid].Should().Be(42L);
    }

    [Fact]
    public async Task Resolve_WithoutAFilter_DoesNotCheckIt()
    {
        var result = await Resolve(withFilter: false, new() { [10] = "A1", [12] = "North" });

        result[ReferenceFid].Should().Be(42L);
        await _recordRepo.DidNotReceive().MatchesReferenceFilterAsync(
            Arg.Any<AppTable>(), Arg.Any<long>(), Arg.Any<IReadOnlyList<ReferenceFilterClause>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resolve_ControllingValueNotKnown_ConditionIsLeftOut()
    {
        // As in ReferenceWriteValidator: a condition whose controlling field isn't part of the values can't be judged.
        var result = await Resolve(withFilter: true, new() { [10] = "A1" });

        result[ReferenceFid].Should().Be(42L);
        await _recordRepo.DidNotReceive().MatchesReferenceFilterAsync(
            Arg.Any<AppTable>(), Arg.Any<long>(), Arg.Any<IReadOnlyList<ReferenceFilterClause>>(), Arg.Any<CancellationToken>());
    }

    // ---- a stored Number as the key (Record ID# key) -----------------------------------------------------------------

    /// <summary>A parent table without a key field: the formula's result is matched against Record ID#. The formula reads a
    /// Number field, whose stored value reads back as DECIMAL(18,4) (2.0000).</summary>
    private (List<AppField> Fields, ReferenceSettings Settings) RecordIdKeyed()
    {
        var parent = new AppTable { Id = 300, AppId = 10, PublicId = Guid.NewGuid(), Name = "Depts", KeyFieldId = null };
        _tableRepo.GetByIdAsync(300, Arg.Any<CancellationToken>()).Returns(parent);
        _fieldRepo.ListByTableAsync(300, Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        _recordRepo.GetIdsByColumnValuesAsync(parent, "Id", Arg.Is<IReadOnlyCollection<object>>(v => v.Contains(2L)), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { [2L] = 2 });
        var settings = new ReferenceSettings { ParentTableId = 300, FormulaExpression = "[DeptNo]", FormulaResultType = "Number" };
        return ([
            new() { Id = 110, Fid = 11, Name = "DeptNo", TypeCode = "Number", PhysicalColumnName = "f_11" },
            new() { Id = 80, Fid = ReferenceFid, Name = "Dept", TypeCode = "Reference", PhysicalColumnName = "f_8",
                Settings = JsonSerializer.Serialize(settings) },
        ], settings);
    }

    [Fact]
    public async Task Resolve_StoredDecimalKey_MatchesRecordId()
    {
        var (fields, _) = RecordIdKeyed();

        var result = await CalculatedReferenceResolver.ResolveAsync(_child, fields, new Dictionary<long, object?> { [11] = 2.0000m }, null,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

        result[ReferenceFid].Should().Be(2L);
    }

    [Fact]
    public async Task ResolveRows_StoredDecimalKey_MatchesRecordId()
    {
        var (fields, settings) = RecordIdKeyed();
        var rows = new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["Id"] = 1L, ["f_11"] = 2.0000m } };

        var parents = await CalculatedReferenceResolver.ResolveRowsAsync(_child, fields, settings, rows,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

        parents[1].Should().Be(2);
    }

    // ---- a write that changes only a controlling field ------------------------------------------------------------

    private Task<Dictionary<long, object?>> ResolveUpdate(Dictionary<long, object?> values, params long[] writtenFids) =>
        CalculatedReferenceResolver.ResolveAsync(_child, ChildFields(true), values, writtenFids,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

    [Fact]
    public async Task Update_OnlyTheControllingFieldChanges_ParentIsJudgedAgain_AndClearedWhenRejected()
    {
        // The formula reads Code, which this update doesn't set; Region (the filter's controlling field) changes.
        FilterAllows(false);

        var result = await ResolveUpdate(new() { [10] = "A1", [12] = "South", [ReferenceFid] = 42L }, 12);

        result.Should().ContainKey(ReferenceFid).WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task Update_OfAnUnrelatedField_LeavesTheParentAlone()
    {
        FilterAllows(false);

        var result = await ResolveUpdate(new() { [10] = "A1", [12] = "South", [ReferenceFid] = 42L }, 99);

        result.Should().NotContainKey(ReferenceFid);
    }

    // ---- a controlling Lookup -------------------------------------------------------------------------------------

    private const long ProjectTableId = 200;
    private const int ProjectFid = 30;       // a hand-picked Reference to Projects
    private const int ProjectRegionFid = 31; // Lookup of Projects.Region (fid 40) through it
    private readonly AppTable _projects = new() { Id = ProjectTableId, AppId = 10, PublicId = Guid.NewGuid(), Name = "Projects" };

    /// <summary>The calculated Reference's filter: the child's Lookup (fid 31) must equal the parent's Region (fid 21). The
    /// Lookup pulls through <paramref name="lookupReferenceFid"/> — the picked Project Reference, or the calculated one.</summary>
    private List<AppField> LookupControlledFields(int lookupReferenceFid)
    {
        var settings = Settings(withFilter: false);
        settings.FilterConditions = [new ReferenceFilterCondition { FormFid = ProjectRegionFid, ParentFid = 21 }];
        _tableRepo.GetByIdAsync(ProjectTableId, Arg.Any<CancellationToken>()).Returns(_projects);
        _fieldRepo.ListByTableAsync(ProjectTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField>
        {
            new() { Id = 400, Fid = 40, Name = "Region", TypeCode = "Text", PhysicalColumnName = "f_40" },
        });
        return
        [
            new() { Id = 100, Fid = 10, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_10" },
            new() { Id = 300, Fid = ProjectFid, Name = "Project", TypeCode = "Reference", PhysicalColumnName = "f_30",
                Settings = JsonSerializer.Serialize(new ReferenceSettings { ParentTableId = ProjectTableId }) },
            new() { Id = 310, Fid = ProjectRegionFid, Name = "Project Region", TypeCode = "Lookup",
                Settings = JsonSerializer.Serialize(new LookupSettings
                    { ReferenceFid = lookupReferenceFid, SourceTableId = ProjectTableId, SourceFid = 40, SourceTypeCode = "Text" }) },
            new() { Id = 80, Fid = ReferenceFid, Name = "Related Parent", TypeCode = "Reference", PhysicalColumnName = "f_8",
                Settings = JsonSerializer.Serialize(settings) },
        ];
    }

    /// <summary>The filter allows the parent unless a clause compares with "South".</summary>
    private void FilterRejectsSouth() =>
        _recordRepo.MatchesReferenceFilterAsync(_parent, 42, Arg.Any<IReadOnlyList<ReferenceFilterClause>>(), Arg.Any<CancellationToken>())
            .Returns(call => !call.Arg<IReadOnlyList<ReferenceFilterClause>>().Any(c => c.Value == "South"));

    [Fact]
    public async Task Resolve_LookupThroughAPickedReference_IsJudgedOnThePickedParentsValue()
    {
        FilterRejectsSouth();
        _recordRepo.GetRowsByIdsAsync(_projects, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>> { [7] = new Dictionary<string, object?> { ["f_40"] = "South" } });

        var result = await CalculatedReferenceResolver.ResolveAsync(_child, LookupControlledFields(ProjectFid),
            new Dictionary<long, object?> { [10] = "A1", [ProjectFid] = 7L }, null, _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

        result[ReferenceFid].Should().BeNull();
    }

    [Fact]
    public async Task Resolve_LookupThroughACalculatedReference_ConditionIsLeftOut()
    {
        // That Reference's parent isn't settled until after the save, so the Lookup's value isn't known here.
        FilterRejectsSouth();

        var result = await CalculatedReferenceResolver.ResolveAsync(_child, LookupControlledFields(ReferenceFid),
            new Dictionary<long, object?> { [10] = "A1", [ReferenceFid] = 42L }, null, _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

        result[ReferenceFid].Should().Be(42L);
        await _recordRepo.DidNotReceive().MatchesReferenceFilterAsync(
            Arg.Any<AppTable>(), Arg.Any<long>(), Arg.Any<IReadOnlyList<ReferenceFilterClause>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_OfTheReferenceAControllingLookupPullsThrough_ParentIsJudgedAgain()
    {
        FilterRejectsSouth();
        _recordRepo.GetRowsByIdsAsync(_projects, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>> { [7] = new Dictionary<string, object?> { ["f_40"] = "South" } });

        var result = await CalculatedReferenceResolver.ResolveAsync(_child, LookupControlledFields(ProjectFid),
            new Dictionary<long, object?> { [10] = "A1", [ProjectFid] = 7L, [ReferenceFid] = 42L }, [ProjectFid],
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

        result.Should().ContainKey(ReferenceFid).WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task ResolveRows_LookupThroughAPickedReference_EachRowUsesItsOwnParent()
    {
        FilterRejectsSouth();
        _recordRepo.GetRowsByIdsAsync(_projects, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var id = call.Arg<IReadOnlyCollection<long>>().Single();
                return new Dictionary<long, IReadOnlyDictionary<string, object?>>
                    { [id] = new Dictionary<string, object?> { ["f_40"] = id == 7 ? "South" : "North" } };
            });
        var rows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["Id"] = 1L, ["f_10"] = "A1", ["f_30"] = 7L },
            new Dictionary<string, object?> { ["Id"] = 2L, ["f_10"] = "A1", ["f_30"] = 9L },
            new Dictionary<string, object?> { ["Id"] = 3L, ["f_10"] = "A1", ["f_30"] = 7L },
        };
        var fields = LookupControlledFields(ProjectFid);
        var settings = JsonSerializer.Deserialize<ReferenceSettings>(fields.Single(f => f.Fid == ReferenceFid).Settings!)!;

        var parents = await CalculatedReferenceResolver.ResolveRowsAsync(_child, fields, settings, rows,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

        parents[1].Should().BeNull();
        parents[2].Should().Be(42);
        parents[3].Should().BeNull();
        // Projects 7 and 9 are each read once (row 3 reuses row 1's lookup value).
        await _recordRepo.Received(2).GetRowsByIdsAsync(
            _projects, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveRows_EachRowIsJudgedOnItsOwnValues_AndRepeatsAreJudgedOnce()
    {
        _recordRepo.MatchesReferenceFilterAsync(_parent, 42, Arg.Any<IReadOnlyList<ReferenceFilterClause>>(), Arg.Any<CancellationToken>())
            .Returns(call => !call.Arg<IReadOnlyList<ReferenceFilterClause>>().Any(c => c.Value == "South"));
        var rows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["Id"] = 1L, ["f_10"] = "A1", ["f_12"] = "North" },
            new Dictionary<string, object?> { ["Id"] = 2L, ["f_10"] = "A1", ["f_12"] = "South" },
            new Dictionary<string, object?> { ["Id"] = 3L, ["f_10"] = "A1", ["f_12"] = "North" },
        };

        var parents = await CalculatedReferenceResolver.ResolveRowsAsync(_child, ChildFields(true), Settings(true), rows,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

        parents[1].Should().Be(42);
        parents[2].Should().BeNull();
        parents[3].Should().Be(42);
        await _recordRepo.Received(2).MatchesReferenceFilterAsync(
            _parent, 42, Arg.Any<IReadOnlyList<ReferenceFilterClause>>(), Arg.Any<CancellationToken>());
    }
}
