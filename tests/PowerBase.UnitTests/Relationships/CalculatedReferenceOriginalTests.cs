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
/// A calculated Reference keeps its formula's value in the hidden "(original)" field while no parent has that key, as
/// Quickbase shows the formula's value; the grid shows it and the re-link job links the record once such a parent is added.
/// </summary>
public class CalculatedReferenceOriginalTests
{
    private const long ParentTableId = 100;
    private const int ReferenceFid = 8;
    private const int OriginalFid = 9;

    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly FormulaEngine _engine = new();

    private readonly AppTable _child = new() { Id = 77, AppId = 10, PublicId = Guid.NewGuid(), Name = "Child" };
    private readonly AppTable _parent = new() { Id = ParentTableId, AppId = 10, PublicId = Guid.NewGuid(), Name = "Parent", KeyFieldId = 501 };

    private static ReferenceSettings Settings(int? originalFid) => new()
    {
        ParentTableId = ParentTableId, RelationshipId = 5, FormulaExpression = "[Code]", FormulaResultType = "Text", OriginalFid = originalFid,
    };

    private static List<AppField> ChildFields(int? originalFid = OriginalFid) =>
    [
        new() { Id = 100, Fid = 10, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_10" },
        new() { Id = 80, Fid = ReferenceFid, Name = "Related Parent", TypeCode = "Reference", PhysicalColumnName = "f_8",
            Settings = JsonSerializer.Serialize(Settings(originalFid)) },
        new() { Id = 90, Fid = OriginalFid, Name = "Related Parent (original)", TypeCode = "Text", PhysicalColumnName = "f_9", IsHidden = true },
    ];

    public CalculatedReferenceOriginalTests()
    {
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parent);
        _tableRepo.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        _relRepo.GetByIdAsync(5, Arg.Any<CancellationToken>()).Returns(new Relationship { Id = 5, ParentTableId = ParentTableId, ChildTableId = 77 });
        var key = new AppField { Id = 501, Fid = 20, Name = "Key", TypeCode = "Text", PhysicalColumnName = "f_20" };
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { key });
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_20", Arg.Is<IReadOnlyCollection<object>>(v => v.Contains("IT")), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { ["IT"] = 1 });
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_20", Arg.Is<IReadOnlyCollection<object>>(v => !v.Contains("IT")), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long>());
    }

    private Task<Dictionary<long, object?>> Resolve(List<AppField> fields, string? code) =>
        CalculatedReferenceResolver.ResolveAsync(_child, fields, new Dictionary<long, object?> { [10] = code }, null,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

    [Fact]
    public async Task Resolve_NoParentHasTheKey_KeepsTheFormulaValueInTheOriginalField()
    {
        var result = await Resolve(ChildFields(), "Account");

        result[ReferenceFid].Should().BeNull();
        result[OriginalFid].Should().Be("Account");
    }

    [Fact]
    public async Task Resolve_ParentFound_ClearsTheOriginalField()
    {
        var result = await Resolve(ChildFields(), "IT");

        result[ReferenceFid].Should().Be(1L);
        result.Should().ContainKey(OriginalFid).WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task Resolve_FormulaReturnsNothing_ClearsTheOriginalField()
    {
        var result = await Resolve(ChildFields(), null);

        result[ReferenceFid].Should().BeNull();
        result.Should().ContainKey(OriginalFid).WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task Resolve_WithoutAnOriginalField_SetsOnlyTheReference()
    {
        var fields = ChildFields(originalFid: null);

        var result = await Resolve(fields, "Account");

        result.Keys.Should().Equal(ReferenceFid);
    }

    [Fact]
    public async Task WriteOriginals_StoresEncryptedTextForUnmatchedRows_AndClearsMatchedOnes()
    {
        var original = ChildFields()[2];
        _recordRepo.EncryptColumnTextsAsync(_child, original, Arg.Any<IReadOnlyDictionary<long, string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IReadOnlyDictionary<long, string>>().ToDictionary(p => p.Key, p => "enc:" + p.Value));
        IReadOnlyDictionary<long, string?>? written = null;
        _recordRepo.SetTextColumnAsync(_child, original, Arg.Do<IReadOnlyDictionary<long, string?>>(v => written = v), Arg.Any<CancellationToken>())
            .Returns(2);

        await CalculatedReferenceResolver.WriteOriginalsAsync(_child, original,
            new Dictionary<long, long?> { [1] = 1, [2] = null, [3] = null },
            new Dictionary<long, string> { [1] = "IT", [2] = "Account" },
            _recordRepo, CancellationToken.None);

        written.Should().BeEquivalentTo(new Dictionary<long, string?> { [1] = null, [2] = "enc:Account", [3] = null });
    }

    [Fact]
    public async Task WriteOriginals_WithoutAnOriginalField_WritesNothing()
    {
        await CalculatedReferenceResolver.WriteOriginalsAsync(_child, null,
            new Dictionary<long, long?> { [2] = null }, new Dictionary<long, string> { [2] = "Account" }, _recordRepo, CancellationToken.None);

        await _recordRepo.DidNotReceiveWithAnyArgs().SetTextColumnAsync(default!, default!, default!, default);
    }
    [Fact]
    public async Task ResolveRows_KeyDiffersOnlyInCase_LinksTheParentTheDatabaseMatched()
    {
        // SQL Server's default collation matches "it" to the parent keyed "IT" and answers with the stored "IT".
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_20", Arg.Is<IReadOnlyCollection<object>>(v => v.Contains("it")), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { ["IT"] = 1 });
        var keyTexts = new Dictionary<long, string>();
        var rows = new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["Id"] = 7L, ["f_10"] = "it" } };

        var result = await CalculatedReferenceResolver.ResolveRowsAsync(_child, ChildFields(), Settings(OriginalFid), rows,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None, keyTextByRow: keyTexts);

        result.Should().Equal(new Dictionary<long, long?> { [7] = 1 });
    }

    [Theory]
    [InlineData("C-3", "c-3", true)]
    [InlineData(" C-3 ", "c-3", true)]
    [InlineData("C-3", "C-4", false)]
    public void KeyValueComparer_Text_IgnoresCaseAndSurroundingSpaces(string a, string b, bool same)
    {
        KeyValueComparer.Instance.Equals(a, b).Should().Be(same);
        if (same) KeyValueComparer.Instance.GetHashCode(a).Should().Be(KeyValueComparer.Instance.GetHashCode(b));
    }

    [Fact]
    public void KeyValueComparer_NumbersAndDates_ComparedByValue()
    {
        KeyValueComparer.Instance.Equals(30m, 30.0000m).Should().BeTrue();
        KeyValueComparer.Instance.GetHashCode(30m).Should().Be(KeyValueComparer.Instance.GetHashCode(30.0000m));
        KeyValueComparer.Instance.Equals(new DateTime(2026, 3, 30), new DateTime(2026, 3, 31)).Should().BeFalse();
    }
}
