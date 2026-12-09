using System.Data;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.UpdateReferenceFormula;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Relationships;

/// <summary>Edge cases of switching a Reference between "chosen by the user" and "calculated by a formula" (Field Type
/// Conversion, 3 Nov feedback): result types, Record ID keys, computed sources, other tables, re-linking and the audit trail.</summary>
public class UpdateReferenceFormulaEdgeCaseTests
{
    private const long ParentTableId = 5;
    private const long ChildTableId = 77;
    private const long RelId = 1;

    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IFieldVersionRepository _versionRepo = Substitute.For<IFieldVersionRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly ITenantUnitOfWork _uow = Substitute.For<ITenantUnitOfWork>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();

    private readonly UpdateReferenceFormulaCommandHandler _handler;
    private readonly AppTable _parent = new() { Id = ParentTableId, AppId = 9, PublicId = Guid.NewGuid(), Name = "Client", KeyFieldId = 50 };
    private readonly AppTable _child = new() { Id = ChildTableId, AppId = 9, PublicId = Guid.NewGuid(), Name = "Task" };
    private readonly List<AppField> _parentFields =
    [
        new() { Id = 50, Fid = 6, AppTableId = ParentTableId, Name = "ID", TypeCode = "Text", PhysicalColumnName = "f_6" },
    ];
    private readonly List<AppField> _childFields;
    private readonly AppField _reference;
    private readonly AppField _otherTableField;
    private string? _savedSettings;
    private IReadOnlyDictionary<long, long?>? _linked;

    private static string ReferenceSettingsJson(string? formula = null, string? type = null, long? relId = RelId) =>
        RelationshipFieldFactory.Serialize(new ReferenceSettings
        {
            RelationshipId = relId, ParentTableId = ParentTableId, ResultTypeCode = "Text", FormulaExpression = formula, FormulaResultType = type,
        });

    public UpdateReferenceFormulaEdgeCaseTests()
    {
        _reference = new AppField
        {
            Id = 100, Fid = 10, PublicId = Guid.NewGuid(), AppTableId = ChildTableId, Name = "Client Ref", TypeCode = "Reference",
            PhysicalColumnName = "f_10", Settings = ReferenceSettingsJson(),
        };
        _childFields =
        [
            new() { Id = 110, Fid = 11, AppTableId = ChildTableId, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_11" },
            new() { Id = 130, Fid = 13, AppTableId = ChildTableId, Name = "Client No", TypeCode = "Number", PhysicalColumnName = "f_13" },
            new() { Id = 140, Fid = 14, AppTableId = ChildTableId, Name = "Client Name", TypeCode = "Lookup", Settings = "{\"referenceFid\":10,\"sourceFid\":6}" },
            new() { Id = 150, Fid = 15, AppTableId = ChildTableId, Name = "Prefix", TypeCode = "Text", PhysicalColumnName = "f_15" },
            new() { Id = 160, Fid = 16, AppTableId = ChildTableId, Name = "Stamp", TypeCode = "DateTime", PhysicalColumnName = "f_16" },
            _reference,
        ];
        _otherTableField = new AppField
        {
            Id = 900, Fid = 10, PublicId = Guid.NewGuid(), AppTableId = 999, Name = "Elsewhere", TypeCode = "Reference", Settings = ReferenceSettingsJson(),
        };

        _handler = new UpdateReferenceFormulaCommandHandler(_relRepo, _tableRepo, _fieldRepo, _recordRepo, new FormulaEngine(),
            new FieldVersionService(_versionRepo, _queryContext), _uow, _auditRepo);

        _uow.Transaction.Returns((IDbTransaction?)null);
        _relRepo.GetByIdAsync(RelId, Arg.Any<CancellationToken>()).Returns(
            new Relationship { Id = RelId, PublicId = Guid.NewGuid(), ParentTableId = ParentTableId, ChildTableId = ChildTableId, ReferenceFieldId = 100, ReferenceFid = 10 });
        _tableRepo.GetByPublicIdAsync(_child.PublicId, Arg.Any<CancellationToken>()).Returns(_child);
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parent);
        _tableRepo.GetByIdAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(_child);
        _tableRepo.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parentFields);
        _fieldRepo.ListByTableAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(_childFields);
        _fieldRepo.GetByPublicIdAsync(_reference.PublicId, Arg.Any<CancellationToken>()).Returns(_reference);
        _fieldRepo.GetByPublicIdAsync(_otherTableField.PublicId, Arg.Any<CancellationToken>()).Returns(_otherTableField);
        _fieldRepo.UpdateAsync(_reference.PublicId, ChildTableId,
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Do<string?>(s => _savedSettings = s),
                Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>())
            .Returns(1);
        _recordRepo.SetReferenceColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<IReadOnlyDictionary<long, long?>>(), Arg.Any<CancellationToken>())
            .Returns(ci => { _linked = ci.Arg<IReadOnlyDictionary<long, long?>>(); return _linked.Count; });
    }

    private UpdateReferenceFormulaCommand Command(string? expression, string? targetTypeCode = null) =>
        new(_child.PublicId, _reference.PublicId, expression, TargetTypeCode: targetTypeCode);

    private ReferenceSettings Saved() =>
        JsonSerializer.Deserialize<ReferenceSettings>(_savedSettings!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private void Rows(params (long Id, string? Code, string? Prefix)[] rows) =>
        _recordRepo.ListAllRowsDecryptedAsync(_child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(rows.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["Id"] = r.Id, ["f_11"] = r.Code, ["f_15"] = r.Prefix,
            }).ToList());

    private void ParentKeys(Dictionary<object, long> byKey) =>
        _recordRepo.GetIdsByColumnValuesAsync(_parent, Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(ci => byKey.Where(kv => ci.Arg<IReadOnlyCollection<object>>().Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value));

    // ── Result type ──

    [Fact]
    public async Task ToFormula_AFormulaOfTheWrongType_ForTheParentKey_IsRefused()
    {
        Rows((1, "A", null));

        var act = () => _handler.HandleAsync(Command("[Client No] + 1"));   // a number, but the parent's key is Text

        await act.Should().ThrowAsync<ValidationException>();
        _savedSettings.Should().BeNull();
    }

    [Fact]
    public async Task ToFormula_WhenTheParentHasNoKeyField_TheFormulaMustReturnARecordIdNumber()
    {
        _parent.KeyFieldId = null;   // the parent is keyed by Record ID#
        Rows((1, "A", null));
        _recordRepo.ListAllRowsDecryptedAsync(_child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["Id"] = 1L, ["f_13"] = 7m } });

        var result = await _handler.HandleAsync(Command("[Client No]"));

        result.IsCalculated.Should().BeTrue();
        Saved().FormulaResultType.Should().Be("Number");
    }

    [Fact]
    public async Task DateKey_FormulaDateTime_IsSavedAsDateTime()
    {
        _parentFields[0].TypeCode = "Date";
        Rows();

        var result = await _handler.HandleAsync(Command("[Stamp]", "Formula_DateTime"));

        result.IsCalculated.Should().BeTrue();
        Saved().FormulaResultType.Should().Be("DateTime");
    }

    [Fact]
    public async Task NonFittingTarget_IsRejected()
    {
        _parent.KeyFieldId = null;   // Record ID# key: a number
        Rows();

        var act = () => _handler.HandleAsync(Command("[Client No]", "Formula_Text"));

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors["targetTypeCode"].Single()
            .Should().Be("This formula type doesn't fit the parent's key.");
        _savedSettings.Should().BeNull();
    }

    [Fact]
    public async Task SameExpression_DifferentTargetType_IsSaved()
    {
        _parentFields[0].TypeCode = "Date";
        _reference.Settings = ReferenceSettingsJson("[fid_16|Stamp]", "Date");
        Rows();

        var result = await _handler.HandleAsync(Command("[Stamp]", "Formula_DateTime"));

        result.IsCalculated.Should().BeTrue();
        _savedSettings.Should().NotBeNull();   // not the "nothing changed" early return
        Saved().FormulaResultType.Should().Be("DateTime");
    }

    [Fact]
    public async Task EmailKey_FormulaNumber_IsRejected()
    {
        _parentFields[0].TypeCode = "Email";
        Rows();

        var act = () => _handler.HandleAsync(Command("[Client No]", "Formula_Number"));

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Should().ContainKey("targetTypeCode");
        _savedSettings.Should().BeNull();
    }

    [Fact]
    public async Task EmailKey_FormulaText_IsAccepted()
    {
        _parentFields[0].TypeCode = "Email";
        Rows();

        var result = await _handler.HandleAsync(Command("[Code]", "Formula_Text"));

        result.IsCalculated.Should().BeTrue();
        Saved().FormulaResultType.Should().Be("Text");
    }

    [Fact]
    public async Task NonFormulaTarget_IsRejected()
    {
        Rows();

        var act = () => _handler.HandleAsync(Command("[Code]", "Text"));

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Should().ContainKey("targetTypeCode");
        _savedSettings.Should().BeNull();
    }

    // ── What the formula may read ──

    [Fact]
    public async Task ToFormula_AFormulaThatReadsALookup_IsRefused()
    {
        var act = () => _handler.HandleAsync(Command("[Client Name]"));

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors["expression"].Single().Should().Contain("Client Name");
        _savedSettings.Should().BeNull();
    }

    [Fact]
    public async Task ToFormula_FieldNamesAreMatchedWhateverTheirCase()
    {
        Rows((1, "A", null));
        ParentKeys(new() { ["A"] = 10 });

        await _handler.HandleAsync(Command("[code]"));

        Saved().FormulaExpression.Should().Be("[fid_11|Code]");
        _linked.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 10 });
    }

    [Fact]
    public async Task ToFormula_AnExpressionOverSeveralFields_BuildsEachRecordsKey()
    {
        Rows((1, "001", "CL-"), (2, "002", "CL-"), (3, null, null));
        ParentKeys(new() { ["CL-001"] = 10, ["CL-002"] = 20 });

        await _handler.HandleAsync(Command("[Prefix] & [Code]"));

        _linked.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 10, [2] = 20, [3] = null });
    }

    // ── Re-linking ──

    [Fact]
    public async Task ToFormula_WhenNoRecordFindsAParent_EveryParentIsCleared()
    {
        Rows((1, "X", null), (2, "Y", null));
        ParentKeys(new());

        var result = await _handler.HandleAsync(Command("[Code]"));

        result.RecordsChanged.Should().Be(2);
        _linked!.Values.Should().OnlyContain(v => v == null);   // what was picked by hand is not kept
    }

    [Fact]
    public async Task ToFormula_ChangingToADifferentFormula_ReLinksAgain()
    {
        _reference.Settings = ReferenceSettingsJson("[fid_11|Code]", "Text");
        Rows((1, "A", "CL-"));
        ParentKeys(new() { ["CL-A"] = 30 });

        var result = await _handler.HandleAsync(Command("[Prefix] & [Code]"));

        result.IsCalculated.Should().BeTrue();
        Saved().FormulaExpression.Should().Be("[fid_15|Prefix] & [fid_11|Code]");
        _linked.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 30 });
    }

    [Fact]
    public async Task ToFormula_ATableWithNoRecords_SavesTheFormulaAndChangesNothing()
    {
        Rows();

        var result = await _handler.HandleAsync(Command("[Code]"));

        result.IsCalculated.Should().BeTrue();
        result.RecordsChanged.Should().Be(0);
        Saved().FormulaExpression.Should().Be("[fid_11|Code]");
    }

    // ── After Change Type (Phase 2): an empty formula, or an unlinked formula field ──

    [Fact]
    public async Task FormulaSave_OnEmptyCalculatedReference_Relinks()
    {
        // Change Type to a formula that fits the key left the Reference with an empty formula and every parent blank.
        _reference.Settings = ReferenceSettingsJson("", "Text");
        Rows((1, "A", null), (2, "B", null));
        ParentKeys(new() { ["A"] = 10 });

        var result = await _handler.HandleAsync(Command("[Code]"));

        result.IsCalculated.Should().BeTrue();
        Saved().FormulaExpression.Should().Be("[fid_11|Code]");
        Saved().FormulaResultType.Should().Be("Text");
        _linked.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 10, [2] = null });
    }

    [Fact]
    public void EmptyFormula_ResolvesEveryRowToBlank_WithoutAnError()
    {
        var settings = new ReferenceSettings { RelationshipId = RelId, ParentTableId = ParentTableId, FormulaExpression = "", FormulaResultType = "Text" };
        var rows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["Id"] = 1L, ["f_11"] = "A" },
            new Dictionary<string, object?> { ["Id"] = 2L, ["f_11"] = "B" },
        };

        var parents = CalculatedReferenceResolver.ResolveRowsAsync(_child, _childFields, settings, rows, _tableRepo, _fieldRepo, _recordRepo,
            _relRepo, new FormulaEngine(), CancellationToken.None).GetAwaiter().GetResult();

        parents.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = null, [2] = null });
    }

    [Fact]
    public async Task FormulaSave_OnUnlinkedFormulaField_TurnsBackIntoReference()
    {
        // Change Type to a formula that doesn't fit the key (Number formula, Text key) left an unlinked Formula field, no column.
        var unlinked = new AppField
        {
            Id = 100, Fid = 10, PublicId = Guid.NewGuid(), AppTableId = ChildTableId, Name = "Client Ref", TypeCode = "Formula_Number",
        };
        _childFields[^1] = unlinked;
        _fieldRepo.GetByPublicIdAsync(unlinked.PublicId, Arg.Any<CancellationToken>()).Returns(unlinked);
        _relRepo.ListByChildTableAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new Relationship { Id = RelId, PublicId = Guid.NewGuid(), ParentTableId = ParentTableId, ChildTableId = ChildTableId, ReferenceFieldId = 100, ReferenceFid = 10 },
        });
        _fieldRepo.UpdateAsync(unlinked.PublicId, ChildTableId,
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Do<string?>(s => _savedSettings = s),
                Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>())
            .Returns(1);
        var columns = Substitute.For<PowerBase.Application.Fields.TypeConversion.IFieldColumnConversionService>();
        columns.CreateFromValuesAsync(default!, default!, default!, default!, default)
            .ReturnsForAnyArgs(new PowerBase.Application.Fields.TypeConversion.ColumnConversionResult(0, 0, 0, []));
        var types = Substitute.For<IFieldTypeRepository>();
        types.GetByCodeAsync("Reference", Arg.Any<CancellationToken>()).Returns(new FieldType { Id = 30, Code = "Reference", SqlDataType = "BIGINT" });
        var schema = Substitute.For<ISchemaEngineService>();
        var handler = new UpdateReferenceFormulaCommandHandler(_relRepo, _tableRepo, _fieldRepo, _recordRepo, new FormulaEngine(),
            new FieldVersionService(_versionRepo, _queryContext), _uow, _auditRepo,
            linkConverter: new PowerBase.Application.Fields.TypeConversion.ReferenceLinkConverter(columns, _recordRepo, _tableRepo, _fieldRepo, types, schema));
        Rows((1, "A", null), (2, "Z", null));
        ParentKeys(new() { ["A"] = 10 });

        var result = await handler.HandleAsync(new UpdateReferenceFormulaCommand(_child.PublicId, unlinked.PublicId, "[Code]", TargetTypeCode: "Formula_Text"));

        result.IsCalculated.Should().BeTrue();
        // First a Reference again: a BIGINT column and TypeCode Reference, in one step with its metadata.
        await columns.Received(1).CreateFromValuesAsync(_child, unlinked,
            Arg.Is<PowerBase.Application.Fields.TypeConversion.FieldTypeMetadata>(m => m.TargetTypeCode == "Reference" && m.FieldTypeId == 30 && m.SqlDataType == "BIGINT"),
            Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<CancellationToken>());
        unlinked.TypeCode.Should().Be("Reference");
        // Then the normal path: the formula is saved and every record linked.
        Saved().FormulaExpression.Should().Be("[fid_11|Code]");
        Saved().FormulaResultType.Should().Be("Text");
        Saved().RelationshipId.Should().Be(RelId);
        _linked.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 10, [2] = null });
    }

    [Fact]
    public async Task FormulaSave_AfterUnlink_ReusesTheExistingOriginal_AndTheFilter()
    {
        var original = new AppField { Id = 180, Fid = 18, PublicId = Guid.NewGuid(), AppTableId = ChildTableId, Name = "Client Ref (original)", TypeCode = "Text", PhysicalColumnName = "f_18" };
        var unlinked = new AppField
        {
            Id = 100, Fid = 10, PublicId = Guid.NewGuid(), AppTableId = ChildTableId, Name = "Client Ref", TypeCode = "Formula_Number",
            Settings = UnlinkedReferenceSettings.Attach(null, RelationshipFieldFactory.Serialize(new ReferenceSettings
            {
                RelationshipId = RelId, ParentTableId = ParentTableId, OriginalFid = 18, FilterDisabled = true, FormulaExpression = "[fid_11|Code]", FormulaResultType = "Text",
            })),
        };
        _childFields[^1] = unlinked;
        _childFields.Add(original);
        _fieldRepo.GetByPublicIdAsync(unlinked.PublicId, Arg.Any<CancellationToken>()).Returns(unlinked);
        _relRepo.ListByChildTableAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new Relationship { Id = RelId, PublicId = Guid.NewGuid(), ParentTableId = ParentTableId, ChildTableId = ChildTableId, ReferenceFieldId = 100, ReferenceFid = 10 },
        });
        _fieldRepo.UpdateAsync(unlinked.PublicId, ChildTableId,
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Do<string?>(s => _savedSettings = s),
                Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>())
            .Returns(1);
        var columns = Substitute.For<PowerBase.Application.Fields.TypeConversion.IFieldColumnConversionService>();
        columns.CreateFromValuesAsync(default!, default!, default!, default!, default)
            .ReturnsForAnyArgs(new PowerBase.Application.Fields.TypeConversion.ColumnConversionResult(0, 0, 0, []));
        var types = Substitute.For<IFieldTypeRepository>();
        types.GetByCodeAsync("Reference", Arg.Any<CancellationToken>()).Returns(new FieldType { Id = 30, Code = "Reference", SqlDataType = "BIGINT" });
        var handler = new UpdateReferenceFormulaCommandHandler(_relRepo, _tableRepo, _fieldRepo, _recordRepo, new FormulaEngine(),
            new FieldVersionService(_versionRepo, _queryContext), _uow, _auditRepo,
            linkConverter: new PowerBase.Application.Fields.TypeConversion.ReferenceLinkConverter(columns, _recordRepo, _tableRepo, _fieldRepo, types));
        Rows((1, "A", null), (2, "Z", null));
        ParentKeys(new() { ["A"] = 10 });

        await handler.HandleAsync(new UpdateReferenceFormulaCommand(_child.PublicId, unlinked.PublicId, "[Code]", TargetTypeCode: "Formula_Text"));

        Saved().OriginalFid.Should().Be(18, "the field's own \"(original)\" field is used again, not a second one");
        Saved().FilterDisabled.Should().BeTrue();
        await _recordRepo.Received().SetTextColumnAsync(_child, original, Arg.Any<IReadOnlyDictionary<long, string?>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FormulaSave_OnAFormulaFieldThatIsNoRelationshipsReference_IsNotFound()
    {
        var formula = new AppField { Id = 170, Fid = 17, PublicId = Guid.NewGuid(), AppTableId = ChildTableId, Name = "F", TypeCode = "Formula_Text" };
        _fieldRepo.GetByPublicIdAsync(formula.PublicId, Arg.Any<CancellationToken>()).Returns(formula);
        _relRepo.ListByChildTableAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(Array.Empty<Relationship>());

        var act = () => _handler.HandleAsync(new UpdateReferenceFormulaCommand(_child.PublicId, formula.PublicId, "[Code]", TargetTypeCode: "Formula_Text"));

        await act.Should().ThrowAsync<NotFoundException>();
    }

    // ── Which field ──

    [Fact]
    public async Task AReferenceOnAnotherTable_IsNotFound()
    {
        var act = () => _handler.HandleAsync(new UpdateReferenceFormulaCommand(_child.PublicId, _otherTableField.PublicId, "[Code]"));

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task AReferenceWithoutARelationship_IsRefused()
    {
        _reference.Settings = ReferenceSettingsJson(relId: null);

        var act = () => _handler.HandleAsync(Command("[Code]"));

        await act.Should().ThrowAsync<ValidationException>();
    }

    // ── Audit trail ──

    [Fact]
    public async Task ToFormula_IsRecordedInTheAuditLogAndVersionHistory()
    {
        Rows((1, "A", null));
        ParentKeys(new() { ["A"] = 10 });

        await _handler.HandleAsync(Command("[Code]"));

        await _auditRepo.Received().LogActivityAsync(Arg.Any<string>(), Arg.Any<string>(), _reference.PublicId.ToString(),
            Arg.Is<string>(s => s.Contains("calculated by a formula")), Arg.Any<long?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<long?>(), Arg.Any<long?>());
        await _uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    // ── Saving records ──

    [Fact]
    public void WithoutCalculated_NothingSubmitted_ReturnsTheSameValues()
    {
        var fields = new List<AppField>(_childFields);
        _reference.Settings = ReferenceSettingsJson("[fid_11|Code]", "Text");
        var empty = new Dictionary<long, object?>();

        CalculatedReferenceResolver.WithoutCalculated(fields, empty).Should().BeSameAs(empty);
    }
}
