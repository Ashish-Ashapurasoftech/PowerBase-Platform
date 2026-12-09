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

/// <summary>
/// A Reference made from a Formula field is calculated: its formula returns the parent's key and the parent record
/// with that key becomes the reference, on every save. What a user submits for it is ignored.
/// </summary>
public class CalculatedReferenceResolverTests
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

    private static string ReferenceSettingsJson(string? expression, string? resultType = "Text") => JsonSerializer.Serialize(new ReferenceSettings
    {
        ParentTableId = ParentTableId, RelationshipId = 5, FormulaExpression = expression, FormulaResultType = resultType,
    });

    private static List<AppField> ChildFields(string? expression, string? resultType = "Text") =>
    [
        new() { Id = 100, Fid = 10, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_10" },
        new() { Id = 110, Fid = 11, Name = "Due", TypeCode = "Date", PhysicalColumnName = "f_11" },
        new() { Id = 120, Fid = 12, Name = "Notes", TypeCode = "Text", PhysicalColumnName = "f_12" },
        new() { Id = 80, Fid = ReferenceFid, Name = "Related Parent", TypeCode = "Reference", PhysicalColumnName = "f_8", Settings = ReferenceSettingsJson(expression, resultType) },
    ];

    public CalculatedReferenceResolverTests()
    {
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parent);
        _tableRepo.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        _relRepo.GetByIdAsync(5, Arg.Any<CancellationToken>()).Returns(new Relationship { Id = 5, ParentTableId = ParentTableId, ChildTableId = 77 });
    }

    private void ParentKey(string typeCode, string column)
    {
        var key = new AppField { Id = 501, Fid = 20, Name = "Key", TypeCode = typeCode, PhysicalColumnName = column };
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { key });
    }

    private void ParentHas(string column, object key, long recordId) =>
        _recordRepo.GetIdsByColumnValuesAsync(_parent, column, Arg.Is<IReadOnlyCollection<object>>(v => v.Contains(key)), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { [key] = recordId });

    private Task<Dictionary<long, object?>> Resolve(List<AppField> fields, Dictionary<long, object?> values, IReadOnlyCollection<long>? written = null) =>
        CalculatedReferenceResolver.ResolveAsync(_child, fields, values, written, _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

    [Fact]
    public void CalculatedFields_ListsOnlyReferencesThatHaveAFormula()
    {
        CalculatedReferenceResolver.CalculatedFields(ChildFields("[Code]")).Select(c => c.Field.Fid).Should().Equal(ReferenceFid);
        CalculatedReferenceResolver.CalculatedFields(ChildFields(null)).Should().BeEmpty();
        CalculatedReferenceResolver.CalculatedFields(ChildFields("   ")).Should().BeEmpty();
    }

    [Fact]
    public void WithoutCalculated_DropsWhatWasSubmittedForACalculatedReference_AndKeepsTheRest()
    {
        var values = new Dictionary<long, object?> { [ReferenceFid] = 999L, [10] = "A1" };

        var kept = CalculatedReferenceResolver.WithoutCalculated(ChildFields("[Code]"), values);

        kept.Should().NotContainKey(ReferenceFid);
        kept[10].Should().Be("A1");
    }

    [Fact]
    public async Task EmptyFormula_IsCalculated_APickedParentIsNotStored()
    {
        // Change Type to a formula type that fits the key: a calculated Reference with an empty formula box (Quickbase live test 2).
        var fields = ChildFields("", "Text");
        var submitted = new Dictionary<long, object?> { [ReferenceFid] = 999L, [10] = "A1" };

        CalculatedReferenceResolver.CalculatedFields(fields).Select(c => c.Field.Fid).Should().Equal(ReferenceFid);
        CalculatedReferenceResolver.IsCalculatedField(fields[^1]).Should().BeTrue();
        PowerBase.Application.Compute.ReferenceFormulaValue.IsCalculated(fields[^1].Settings).Should().BeTrue();
        CalculatedReferenceResolver.WithoutCalculated(fields, submitted).Should().NotContainKey(ReferenceFid);
        var resolved = await Resolve(fields, submitted);
        resolved.Should().ContainKey(ReferenceFid).WhoseValue.Should().BeNull();
        await _recordRepo.DidNotReceiveWithAnyArgs().GetIdsByColumnValuesAsync(default!, default!, default!, default);
    }

    [Fact]
    public void ABlankFormulaWithoutAResultType_IsStillANormalReference()
    {
        CalculatedReferenceResolver.CalculatedFields(ChildFields("", null)).Should().BeEmpty();
        CalculatedReferenceResolver.CalculatedFields(ChildFields("  ", "Text")).Should().BeEmpty();
    }

    [Fact]
    public void WithoutCalculated_ANormalReference_IsLeftAlone()
    {
        var values = new Dictionary<long, object?> { [ReferenceFid] = 999L };

        CalculatedReferenceResolver.WithoutCalculated(ChildFields(null), values).Should().ContainKey(ReferenceFid);
    }

    [Fact]
    public async Task Resolve_FindsTheParentWhoseKeyTheFormulaReturns()
    {
        ParentKey("Text", "f_20");
        ParentHas("f_20", "A1", 42);

        var result = await Resolve(ChildFields("[Code]"), new() { [10] = "A1" });

        result[ReferenceFid].Should().Be(42L);
    }

    [Fact]
    public async Task Resolve_AnExpressionOverSeveralFields_BuildsTheKey()
    {
        ParentKey("Text", "f_20");
        ParentHas("f_20", "A1-x", 7);

        var result = await Resolve(ChildFields("[Code] & \"-\" & [Notes]"), new() { [10] = "A1", [12] = "x" });

        result[ReferenceFid].Should().Be(7L);
    }

    [Fact]
    public async Task Resolve_NoParentHasThatKey_ClearsTheReference()
    {
        ParentKey("Text", "f_20");
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_20", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long>());

        var result = await Resolve(ChildFields("[Code]"), new() { [10] = "nobody" });

        result.Should().ContainKey(ReferenceFid);
        result[ReferenceFid].Should().BeNull();
    }

    [Fact]
    public async Task Resolve_ABlankKey_ClearsTheReferenceWithoutLookingAnyoneUp()
    {
        ParentKey("Text", "f_20");

        var result = await Resolve(ChildFields("[Code]"), new() { [10] = "" });

        result[ReferenceFid].Should().BeNull();
        await _recordRepo.DidNotReceive().GetIdsByColumnValuesAsync(Arg.Any<AppTable>(), Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resolve_AKeyThatLooksLikeANumber_IsMatchedAsAKey_NotAsARecordId()
    {
        // The parent's key is text "5"; a parent record whose Record ID# is 5 must not be picked by mistake.
        ParentKey("Text", "f_20");
        ParentHas("f_20", "5", 88);

        var result = await Resolve(ChildFields("[Code]"), new() { [10] = "5" });

        result[ReferenceFid].Should().Be(88L);
    }

    [Fact]
    public async Task Resolve_ADateKey_IsMatchedAgainstTheParentsDateColumn()
    {
        ParentKey("Date", "f_21");
        ParentHas("f_21", new DateTime(2026, 1, 5), 31);

        var result = await Resolve(ChildFields("[Due]", "Date"), new() { [11] = new DateTime(2026, 1, 5) });

        result[ReferenceFid].Should().Be(31L);
    }

    [Fact]
    public async Task Resolve_OnUpdate_LeavesTheReferenceAloneWhenNoFieldItsFormulaReadsIsWritten()
    {
        ParentKey("Text", "f_20");

        var result = await Resolve(ChildFields("[Code]"), new() { [10] = "A1", [12] = "new note" }, written: new long[] { 12 });

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Resolve_OnUpdate_RecalculatesWhenAFieldItsFormulaReadsIsWritten()
    {
        ParentKey("Text", "f_20");
        ParentHas("f_20", "B2", 55);

        var result = await Resolve(ChildFields("[Code]"), new() { [10] = "B2", [12] = "x" }, written: new long[] { 10 });

        result[ReferenceFid].Should().Be(55L);
    }

    [Fact]
    public async Task Resolve_AFormulaThatNoLongerCompiles_LeavesTheStoredParentAlone()
    {
        ParentKey("Text", "f_20");

        var result = await Resolve(ChildFields("[A field that was deleted]"), new() { [10] = "A1" });

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Resolve_NoCalculatedReference_DoesNothing()
    {
        var result = await Resolve(ChildFields(null), new() { [10] = "A1" });

        result.Should().BeEmpty();
        await _tableRepo.DidNotReceive().ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }
}
