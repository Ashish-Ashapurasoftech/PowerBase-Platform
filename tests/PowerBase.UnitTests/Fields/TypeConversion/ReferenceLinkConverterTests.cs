using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.UpdateReferenceFormula;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Fields.Settings;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>Change Type moving a relationship's reference field between linked and unlinked (spec §8): unlink keeps each record's
/// parent key value as plain data, relink matches values back to parents, a formula type applies at once with an empty formula.</summary>
public class ReferenceLinkConverterTests
{
    private readonly IAppRepository _apps = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tables = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();
    private readonly IFieldTypeRepository _types = Substitute.For<IFieldTypeRepository>();
    private readonly IRecordRepository _records = Substitute.For<IRecordRepository>();
    private readonly IRelationshipRepository _rels = Substitute.For<IRelationshipRepository>();
    private readonly ISchemaEngineService _schema = Substitute.For<ISchemaEngineService>();
    private readonly IFieldReferenceIndexer _indexer = Substitute.For<IFieldReferenceIndexer>();
    private readonly FakeColumns _columns = new();

    private static readonly App TheApp = new() { Id = 7, Name = "App", PublicId = Guid.NewGuid() };
    private static readonly AppTable Child = new() { Id = 1, AppId = 7, Name = "Child", PublicId = Guid.NewGuid() };
    private readonly AppTable _parent = new() { Id = 2, AppId = 7, Name = "Parent", PublicId = Guid.NewGuid() };
    private static readonly Relationship Rel = new()
    {
        Id = 9, PublicId = Guid.NewGuid(), AppId = 7, ParentTableId = 2, ChildTableId = 1, ReferenceFieldId = 100, ReferenceFid = 20,
    };
    private readonly AppField _parentCode = new() { Id = 50, AppTableId = 2, Fid = 6, Name = "code", Label = "Code", TypeCode = "Text" };

    private static readonly Dictionary<string, (int Id, string Sql)> Types = new()
    {
        ["Reference"] = (30, "BIGINT"), ["Text"] = (1, "NVARCHAR(MAX)"), ["Number"] = (4, "DECIMAL(18,4)"), ["Date"] = (10, "DATE"),
        ["MultiSelect"] = (19, "NVARCHAR(MAX)"), ["ReportLink"] = (25, "NVARCHAR(MAX)"), ["Formula_Number"] = (40, "NVARCHAR(MAX)"),
        ["Formula_Text"] = (41, "NVARCHAR(MAX)"), ["Currency"] = (5, "DECIMAL(18,4)"), ["TextMultiLine"] = (2, "NVARCHAR(MAX)"), ["SingleSelect"] = (12, "NVARCHAR(MAX)"),
        ["Formula_Date"] = (42, "NVARCHAR(MAX)"), ["Formula_DateTime"] = (43, "NVARCHAR(MAX)"),
    };

    public ReferenceLinkConverterTests()
    {
        _tables.GetByPublicIdAsync(Child.PublicId, Arg.Any<CancellationToken>()).Returns(Child);
        _tables.GetByPublicIdAsync(_parent.PublicId, Arg.Any<CancellationToken>()).Returns(_parent);
        _tables.GetByIdAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(Child);
        _tables.GetByIdAsync(_parent.Id, Arg.Any<CancellationToken>()).Returns(_parent);
        _apps.GetByIdAsync(TheApp.Id, Arg.Any<CancellationToken>()).Returns(TheApp);
        _rels.ListByTableAsync(default, default).ReturnsForAnyArgs(new[] { Rel });
        _rels.ListByChildTableAsync(default, default).ReturnsForAnyArgs(new[] { Rel });
        _rels.ListByParentTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.GetByIdAsync(Rel.Id, Arg.Any<CancellationToken>()).Returns(Rel);
        _fields.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<AppField>());
        _fields.ListByTableAsync(_parent.Id, Arg.Any<CancellationToken>()).Returns(new[] { _parentCode });
        _fields.GetByIdInTableAsync(_parentCode.Id, _parent.Id, Arg.Any<CancellationToken>()).Returns(_parentCode);
        foreach (var (code, (id, sql)) in Types)
            _types.GetByCodeAsync(code, Arg.Any<CancellationToken>()).Returns(new FieldType { Id = id, Code = code, SqlDataType = sql });
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    private static AppField RefField(string? formula = null, string? formulaType = null) => new()
    {
        Id = 100, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 20, Name = "ref", Label = "Parent", TypeCode = "Reference",
        FieldTypeId = 30,
        Settings = RelationshipFieldFactory.Serialize(new ReferenceSettings
        {
            RelationshipId = Rel.Id, ParentTableId = 2, ResultTypeCode = "Number", FormulaExpression = formula, FormulaResultType = formulaType,
        }),
    };

    /// <summary>The relationship's reference field after an unlink: a plain field of <paramref name="typeCode"/>.</summary>
    private static AppField Unlinked(string typeCode, string? settings = null) => new()
    {
        Id = 100, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 20, Name = "ref", Label = "Parent", TypeCode = typeCode,
        Settings = settings,
    };

    private void Table(AppField field)
    {
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { field });
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
    }

    private void TextKey() => _parent.KeyFieldId = _parentCode.Id;

    private FieldTypeChangeAnalyzer Analyzer() => new(_fields, _tables, _rels, new FormulaEngine(), _columns);

    private FieldTypeChangePlanner Planner() =>
        new(_apps, _tables, _fields, _types, Substitute.For<IAppUserRepository>(), Substitute.For<IUserRepository>(), _records,
            Substitute.For<IFormulaProjector>(), Substitute.For<IRelationalProjector>(), _columns, Analyzer());

    private ReferenceLinkConverter Converter() => new(_columns, _records, _tables, _fields, _types, _schema);

    private ChangeFieldTypeCommandHandler Handler() => new(
        Planner(), Analyzer(), _columns, _fields, _schema, _records,
        Substitute.For<IAzureSearchService>(), Substitute.For<IMessagePublisher>(), Substitute.For<IQueryContext>(),
        Substitute.For<IAuditRepository>(), _indexer, _rels, tableRepo: _tables, linkConverter: Converter(),
        referenceFormula: new UpdateReferenceFormulaCommandHandler(_rels, _tables, _fields, _records, new FormulaEngine(),
            new PowerBase.Application.Fields.Versioning.FieldVersionService(_versionRepo, Substitute.For<IQueryContext>()), _uow,
            Substitute.For<IAuditRepository>(), _indexer, linkConverter: Converter()));

    private readonly PowerBase.Application.Common.Interfaces.IFieldVersionRepository _versionRepo =
        Substitute.For<PowerBase.Application.Common.Interfaces.IFieldVersionRepository>();
    private readonly ITenantUnitOfWork _uow = Substitute.For<ITenantUnitOfWork>();

    private Task<ChangeFieldTypeResultDto> Change(AppField field, string target, ReportLinkTargetDto? reportLink = null) =>
        Handler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, field.PublicId, target, "why", reportLink));

    private static ReferenceSettings ReferenceSettingsOf(string? json) =>
        JsonSerializer.Deserialize<ReferenceSettings>(json!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    // ---- unlink --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Unlink_ToText_HoldsParentKey()
    {
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L, [2] = null });   // Record ID# key: row 1's parent is record 8

        var result = await Change(field, "Text");

        _columns.Values.Should().BeEquivalentTo(new Dictionary<long, object?> { [1] = "8", [2] = null });
        _columns.Metadata!.TargetTypeCode.Should().Be("Text");
        _columns.Metadata.FieldTypeId.Should().Be(Types["Text"].Id);
        // A plain field (the relationship keeps it by its field id); its Reference settings wait under the reserved key.
        UnlinkedReferenceSettings.Strip(_columns.Metadata.Settings).Should().BeNull();
        UnlinkedReferenceSettings.Read(_columns.Metadata.Settings)!.RelationshipId.Should().Be(Rel.Id);
        result.NewTypeCode.Should().Be("Text");
        await _records.DidNotReceiveWithAnyArgs().GetRowsByIdsAsync(default!, default!, default!, default);
        await _rels.DidNotReceiveWithAnyArgs().SoftDeleteAsync(default, default);   // the relationship is kept
    }

    [Fact]
    public async Task Unlink_WithATextKey_HoldsTheParentsKeyValue()
    {
        TextKey();
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L, [2] = 9L, [3] = 99L });
        _records.GetRowsByIdsAsync(_parent, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>>
            {
                [8] = new Dictionary<string, object?> { ["Id"] = 8L, ["f_6"] = "Sales" },
                [9] = new Dictionary<string, object?> { ["Id"] = 9L, ["f_6"] = "Ops" },
            });

        await Change(field, "TextMultiLine");   // doesn't fit a Text key: unlinked

        _columns.Values.Should().BeEquivalentTo(new Dictionary<long, object?> { [1] = "Sales", [2] = "Ops", [3] = null });
        _columns.Metadata!.TargetTypeCode.Should().Be("TextMultiLine");
    }

    [Fact]
    public async Task Unlink_ToDate_FromNumberKey_IsBlank()
    {
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L });

        var result = await Change(field, "Date");

        _columns.Values[1].Should().BeNull();
        _columns.Metadata!.TargetTypeCode.Should().Be("Date");
        result.ValuesBlanked.Should().Be(1);
    }

    [Fact]
    public async Task Unlink_ToReportLink_DropsValues()
    {
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L });

        await Change(field, "ReportLink", new ReportLinkTargetDto(_parent.PublicId, 6, null));

        _columns.HasColumn.Should().BeFalse();
        _columns.Metadata!.TargetTypeCode.Should().Be("ReportLink");
        _columns.Metadata.Settings.Should().Contain("\"targetFid\":6");
    }

    [Fact]
    public async Task Unlink_ToMultiSelect_OneItemEach()
    {
        TextKey();
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L, [2] = 9L });
        _records.GetRowsByIdsAsync(_parent, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>>
            {
                [8] = new Dictionary<string, object?> { ["Id"] = 8L, ["f_6"] = "North; South" },
                [9] = new Dictionary<string, object?> { ["Id"] = 9L, ["f_6"] = "Ops" },
            });

        await Change(field, "MultiSelect");

        _columns.Values[1].Should().Be("[\"North; South\"]", "each value is kept as one item, as in Quickbase");
        _columns.Values[2].Should().Be("[\"Ops\"]");
        _columns.Metadata!.Settings.Should().Contain("North; South").And.Contain("Ops");
    }

    // ---- relink --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Relink_MatchesKeys_AndBlanksMisses()
    {
        var field = Unlinked("Text");
        Table(field);
        _columns.Column(new() { [1] = "8", [2] = "Sales", [3] = "Dept 11", [4] = "0010", [5] = null });
        _records.GetIdsByColumnValuesAsync(_parent, "Id", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IReadOnlyCollection<object>>().Where(v => v is long id && id is 8 or 10 or 11).ToDictionary(v => v, v => (long)v));

        var result = await Change(field, "Number");

        _columns.Values.Should().BeEquivalentTo(new Dictionary<long, object?> { [1] = 8L, [2] = null, [3] = 11L, [4] = 10L, [5] = null });
        _columns.Metadata!.TargetTypeCode.Should().Be("Reference");
        _columns.Metadata.FieldTypeId.Should().Be(Types["Reference"].Id);
        _columns.Metadata.SqlDataType.Should().Be("BIGINT");
        var settings = ReferenceSettingsOf(_columns.Metadata.Settings);
        settings.RelationshipId.Should().Be(Rel.Id);
        settings.ParentTableId.Should().Be(_parent.Id);
        settings.ResultTypeCode.Should().Be("Number");
        result.NewTypeCode.Should().Be("Number");
        // The new BIGINT column gets the reference index every relationship read seeks with.
        await _schema.Received(1).AddColumnAsync(Child, Arg.Is<AppField>(f => f.Id == field.Id && f.TypeCode == "Reference"), Arg.Any<CancellationToken>());
        await _indexer.Received(1).ReindexRelationshipAsync(Rel.PublicId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Relink_WithATextKey_MatchesTheKeyIgnoringCase()
    {
        TextKey();
        var field = Unlinked("TextMultiLine");
        Table(field);
        _columns.Column(new() { [1] = "sales", [2] = "Nope" });
        _records.GetIdsByColumnValuesAsync(_parent, "f_6", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { ["Sales"] = 8 });

        await Converter().RelinkAsync(Child, field, Rel, "Text", CancellationToken.None);

        _columns.Values.Should().BeEquivalentTo(new Dictionary<long, object?> { [1] = 8L, [2] = null });
    }

    [Fact]
    public async Task Relink_OfAnUnlinkedFormulaField_MatchesItsResults()
    {
        var field = Unlinked("Formula_Text", """{"expression":"[x]"}""");
        _records.GetIdsByColumnValuesAsync(_parent, "Id", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { [8L] = 8 });

        await Converter().RelinkAsync(Child, field, Rel, "Number", CancellationToken.None,
            evaluatedValues: new Dictionary<long, object?> { [1] = "8", [2] = "x", [3] = null });

        _columns.HasColumn.Should().BeTrue();
        _columns.Values.Should().BeEquivalentTo(new Dictionary<long, object?> { [1] = 8L, [2] = null, [3] = null });
        _columns.Metadata!.TargetTypeCode.Should().Be("Reference");
    }

    [Fact]
    public async Task ReferenceToFormula_OfTheTypeItsFormulaAlreadyHas_IsRefused_NothingChanges()
    {
        var field = RefField(formula: "[fid_1|n]", formulaType: "Number");
        Table(field);
        _columns.Column(new() { [1] = 8L });

        var act = () => Change(field, "Formula_Number");

        (await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.ValidationException>()).Which.Errors["targetTypeCode"]
            .Should().Equal("The field already has this type.");
        _columns.Values[1].Should().Be(8L);
        _columns.Metadata.Should().BeNull();
    }

    [Fact]
    public async Task UnlinkedReportLink_ToText_IsANewEmptyColumn_AndStaysUnlinked()
    {
        var field = Unlinked("ReportLink", """{"targetTablePublicId":"x","targetFid":6}""");
        Table(field);

        var result = await Change(field, "Text");

        _columns.HasColumn.Should().BeTrue();
        _columns.Values.Values.Should().AllSatisfy(v => v.Should().BeNull());
        _columns.Metadata!.TargetTypeCode.Should().Be("Text");
        _columns.Metadata.Settings.Should().BeNull();
        result.NewTypeCode.Should().Be("Text");
        await _records.DidNotReceiveWithAnyArgs().GetIdsByColumnValuesAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task UnlinkedReportLink_ToAFittingType_IsRelinked_EveryParentBlank()
    {
        var field = Unlinked("ReportLink", """{"targetTablePublicId":"x","targetFid":6}""");
        Table(field);

        await Change(field, "Number");

        _columns.HasColumn.Should().BeTrue();
        _columns.Values.Values.Should().AllSatisfy(v => v.Should().BeNull());
        _columns.Metadata!.TargetTypeCode.Should().Be("Reference");
        ReferenceSettingsOf(_columns.Metadata.Settings).RelationshipId.Should().Be(Rel.Id);
    }

    // ---- formula types -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ReferenceToFormula_AppliesAtOnce_EmptyFormula_AllParentsBlank()
    {
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L, [2] = 9L });

        var result = await Change(field, "Formula_Number");

        _columns.Values.Values.Should().AllSatisfy(v => v.Should().BeNull());
        _columns.Metadata!.FieldTypeId.Should().Be(Types["Reference"].Id, "a formula that fits the key keeps the field a (calculated) reference");
        _columns.Metadata.TargetTypeCode.Should().Be("Reference");
        var settings = ReferenceSettingsOf(_columns.Metadata.Settings);
        settings.FormulaExpression.Should().BeEmpty();
        settings.FormulaResultType.Should().Be("Number");
        settings.RelationshipId.Should().Be(Rel.Id);
        result.NewTypeCode.Should().Be("Formula_Number");
        await _schema.Received(1).AddColumnAsync(Child, Arg.Is<AppField>(f => f.Id == field.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnlinkToFormula_DropsTheColumn_WithAnEmptyFormula()
    {
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L });

        await Change(field, "Formula_Text");

        _columns.HasColumn.Should().BeFalse();
        _columns.Metadata!.TargetTypeCode.Should().Be("Formula_Text");
        FormulaTypeMap.ExpressionAndType("Formula_Text", _columns.Metadata.Settings).Should().BeNull("the formula starts empty");
    }

    [Fact]
    public async Task Preview_UnlinkKinds_ArePlain_NoWarningsOrCounts()
    {
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L });

        foreach (var target in new[] { "Text", "Formula_Number", "Formula_Text" })
        {
            var preview = await new PreviewFieldTypeChangeQueryHandler(Planner(), Analyzer(), _columns, _tables)
                .HandleAsync(new PreviewFieldTypeChangeQuery(Child.PublicId, field.PublicId, target));

            preview.CanChange.Should().BeTrue(target);
            preview.Warnings.Should().BeEmpty(target);
            preview.TotalRecords.Should().Be(0, target);
        }
        _columns.Previews.Should().Be(0, "the preview doesn't read the values");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"expression":""}""")]
    public void EmptyFormula_EvaluatesToBlank_WithoutAnError(string? settings)
    {
        var qc = Substitute.For<IQueryContext>();
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var projector = new FormulaProjector(new FormulaEngine(), qc, runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(), Substitute.For<IAppRepository>());
        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 1, Name = "n", TypeCode = "Number" },
            new() { Id = 20, Fid = 20, Name = "ref", TypeCode = "Formula_Text", Settings = settings },
            new() { Id = 21, Fid = 21, Name = "uses", TypeCode = "Formula_Text", Settings = """{"expression":"[ref] & \"x\""}""" },
            new() { Id = 22, Fid = 22, Name = "num", TypeCode = "Formula_Number", Settings = settings },
        };
        var rows = new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["f_1"] = 3m } };

        var result = projector.Project(fields, rows);

        result[0].GetValueOrDefault(20).Should().BeNull();
        result[0].GetValueOrDefault(22).Should().BeNull();
        result[0].GetValueOrDefault(21).Should().Be("x", "a formula reading it sees a blank value");
        // Reports that work a numeric formula out in SQL leave an empty one to the projector (blank), not a SQL error.
        SqlFormulaFields.Build(fields, isAppEncrypted: false).Should().NotContainKey(22);
    }

    // ---- fix round 1 ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task UnlinkThenRelink_RestoresTheDropdownFilterAndTheOriginal()
    {
        var field = RefField();
        field.Settings = RelationshipFieldFactory.Serialize(new ReferenceSettings
        {
            RelationshipId = Rel.Id, ParentTableId = 2, ResultTypeCode = "Number", FilterTree = "{\"op\":\"and\"}", FilterDisabled = true,
            ShowAllWhenBlank = true, OriginalFid = 30, OriginalTypeCode = "Text",
        });
        Table(field);
        _columns.Column(new() { [1] = 8L });

        await Change(field, "Text");

        var unlinkedSettings = _columns.Metadata!.Settings;
        new TextSettingsValidator().Validate(unlinkedSettings).Should().BeEmpty("the kept Reference settings don't disturb the new type's validation");
        UnlinkedReferenceSettings.Read(unlinkedSettings)!.OriginalFid.Should().Be(30);

        var unlinked = Unlinked("Text", unlinkedSettings);
        Table(unlinked);
        _columns.Column(new() { [1] = "8" });
        _records.GetIdsByColumnValuesAsync(_parent, "Id", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { [8L] = 8 });

        await Change(unlinked, "Number");

        var restored = ReferenceSettingsOf(_columns.Metadata!.Settings);
        restored.FilterTree.Should().Be("{\"op\":\"and\"}");
        restored.FilterDisabled.Should().BeTrue();
        restored.ShowAllWhenBlank.Should().BeTrue();
        restored.OriginalFid.Should().Be(30);
        restored.OriginalTypeCode.Should().Be("Text");
        restored.ResultTypeCode.Should().Be("Number");
        restored.FormulaExpression.Should().BeNull();
        UnlinkedReferenceSettings.RawOf(_columns.Metadata.Settings).Should().BeNull();
        _columns.Values[1].Should().Be(8L);
    }

    [Fact]
    public async Task UnlinkedText_ToAnotherUnlinkedType_KeepsTheReferenceSettings()
    {
        var kept = UnlinkedReferenceSettings.Attach(null, RelationshipFieldFactory.Serialize(new ReferenceSettings { RelationshipId = Rel.Id, OriginalFid = 30 }));
        var field = Unlinked("Text", kept);
        Table(field);
        _columns.Column(new() { [1] = "2026-01-05" });

        await Change(field, "Date");   // doesn't fit a Record ID# key: an ordinary Change Type, still unlinked

        UnlinkedReferenceSettings.Read(_columns.Metadata!.Settings)!.OriginalFid.Should().Be(30);
    }

    [Fact]
    public async Task CalculatedReference_ToANonFittingFormulaType_KeepsTheFormula()
    {
        var field = RefField(formula: "[fid_1|n] + 1", formulaType: "Number");
        Table(field);
        _columns.Column(new() { [1] = 8L });

        await Change(field, "Formula_Text");   // a Record ID# key is a number: a text formula unlinks

        _columns.HasColumn.Should().BeFalse();
        FormulaTypeMap.ExpressionAndType("Formula_Text", _columns.Metadata!.Settings)!.Value.Expression.Should().Be("[fid_1|n] + 1");
    }

    [Fact]
    public async Task CalculatedReference_ToAnotherFittingFormulaType_KeepsTheFormula_AndRelinks()
    {
        _parentCode.TypeCode = "Date";
        TextKey();
        var stamp = new AppField { Id = 116, AppTableId = Child.Id, Fid = 16, Name = "Stamp", TypeCode = "DateTime", PhysicalColumnName = "f_16" };
        var field = RefField(formula: "[fid_16|Stamp]", formulaType: "Date");
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { field, stamp });
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
        _tables.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        string? saved = null;
        _fields.UpdateAsync(field.PublicId, Child.Id, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Do<string?>(x => saved = x), Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>())
            .Returns(1);
        _records.ListAllRowsDecryptedAsync(Child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["Id"] = 1L, ["f_16"] = new DateTime(2026, 1, 5) } });
        _records.GetIdsByColumnValuesAsync(_parent, "f_6", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { [new DateTime(2026, 1, 5)] = 8 });
        IReadOnlyDictionary<long, long?>? linked = null;
        _records.SetReferenceColumnAsync(Child, Arg.Any<AppField>(), Arg.Do<IReadOnlyDictionary<long, long?>>(x => linked = x), Arg.Any<CancellationToken>())
            .Returns(1);
        _columns.Column(new() { [1] = 3L });

        await Change(field, "Formula_DateTime");

        var settings = ReferenceSettingsOf(saved);
        settings.FormulaExpression.Should().Be("[fid_16|Stamp]", "the formula is kept, as Formula → Formula keeps it");
        settings.FormulaResultType.Should().Be("DateTime");
        linked.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 8 });
        _columns.Metadata.Should().BeNull("the column is re-linked through the formula, not emptied");
    }

    [Fact]
    public async Task UnlinkedText_ToAFittingFormula_RunsTheAnalyzer_AndEmptiesItsColumn()
    {
        var kept = UnlinkedReferenceSettings.Attach(null, RelationshipFieldFactory.Serialize(new ReferenceSettings { RelationshipId = Rel.Id, OriginalFid = 30 }));
        var field = Unlinked("Text", kept);
        Table(field);
        _columns.Column(new() { [1] = "8" });

        await Change(field, "Formula_Number");

        _columns.EncryptionChecks.Should().BeGreaterThan(0, "a field whose type really changes is checked like any Change Type");
        _columns.HasColumn.Should().BeTrue();
        _columns.Values[1].Should().BeNull();
        _columns.Metadata!.TargetTypeCode.Should().Be("Reference");
        var settings = ReferenceSettingsOf(_columns.Metadata.Settings);
        settings.FormulaExpression.Should().BeEmpty();
        settings.FormulaResultType.Should().Be("Number");
        settings.OriginalFid.Should().Be(30, "the Reference settings kept while unlinked come back");
    }

    [Fact]
    public async Task LinkedReference_ToAFittingFormula_SkipsTheAnalyzer()
    {
        var field = RefField();
        Table(field);
        _columns.Column(new() { [1] = 8L });

        await Change(field, "Formula_Number");

        _columns.EncryptionChecks.Should().Be(0);
    }

    [Fact]
    public async Task Unlink_ToSingleSelect_BuildsChoices()
    {
        var field = RefField();   // Record ID# key: a Single-select doesn't fit a number, so it unlinks
        Table(field);
        _columns.Column(new() { [1] = 8L, [2] = 9L, [3] = 8L });

        await Change(field, "SingleSelect");

        _columns.Values.Should().BeEquivalentTo(new Dictionary<long, object?> { [1] = "8", [2] = "9", [3] = "8" });
        var options = System.Text.Json.Nodes.JsonNode.Parse(_columns.Metadata!.Settings!)!["options"]!.AsArray().Select(o => o!.GetValue<string>());
        options.Should().BeEquivalentTo("8", "9");
    }

    [Fact]
    public async Task ToEmptyFormula_WhenClearingTheOriginalsFails_TheChangeStillCompletes()
    {
        var field = RefField();
        field.Settings = RelationshipFieldFactory.Serialize(new ReferenceSettings
        {
            RelationshipId = Rel.Id, ParentTableId = 2, ResultTypeCode = "Number", OriginalFid = 30,
        });
        var original = new AppField { Id = 130, AppTableId = Child.Id, Fid = 30, Name = "Parent (original)", TypeCode = "Text" };
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { field, original });
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
        _records.ListUnlinkedOriginalsAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs<IReadOnlyList<(long Id, string Text)>>(_ => throw new TimeoutException("slow"));
        _columns.Column(new() { [1] = 8L });

        var result = await Change(field, "Formula_Number");

        result.NewTypeCode.Should().Be("Formula_Number");
        await _indexer.Received(1).ReindexFieldAsync(field.PublicId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnlinkedText_ToReportLink_ThenToNumber_EndsLinkedAndBlank()
    {
        // An unlinked Text field with a column becomes a Report Link: the column must go, or every way back fails on "already exists".
        var field = Unlinked("Text");
        Table(field);
        _columns.Column(new() { [1] = "A", [2] = "B" });

        await Change(field, "ReportLink", new ReportLinkTargetDto(_parent.PublicId, 6, null));
        _columns.HasColumn.Should().BeFalse("a Report Link has no column");

        var link = Unlinked("ReportLink", _columns.Metadata!.Settings);
        Table(link);
        await Change(link, "Number");

        _columns.Metadata!.TargetTypeCode.Should().Be("Reference");
        _columns.HasColumn.Should().BeTrue();
        _columns.Values.Values.Should().OnlyContain(v => v == null);
    }

    [Fact]
    public async Task UnlinkedText_ToReportLink_ThenToText_StaysUnlinkedWithAnEmptyColumn()
    {
        var field = Unlinked("Text");
        Table(field);
        _columns.Column(new() { [1] = "A" });

        await Change(field, "ReportLink", new ReportLinkTargetDto(_parent.PublicId, 6, null));
        var link = Unlinked("ReportLink", _columns.Metadata!.Settings);
        Table(link);
        await Change(link, "Text");

        _columns.Metadata!.TargetTypeCode.Should().Be("Text");
        _columns.HasColumn.Should().BeTrue();
    }

    [Fact]
    public async Task Relink_ClearsTheStaleOriginalText()
    {
        TextKey();
        var settings = UnlinkedReferenceSettings.Attach(null, RelationshipFieldFactory.Serialize(new ReferenceSettings { RelationshipId = Rel.Id, OriginalFid = 30 }));
        var field = Unlinked("Text", settings);
        var original = new AppField { Id = 130, AppTableId = Child.Id, Fid = 30, Name = "Parent (original)", TypeCode = "Text" };
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { field, original });
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
        _records.ListUnlinkedOriginalsAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs<IReadOnlyList<(long Id, string Text)>>(new[] { (1L, "old text") });
        _columns.Column(new() { [1] = "nomatch" });

        await Converter().RelinkAsync(Child, field, Rel, "Text", CancellationToken.None);

        await _records.Received(1).SetTextColumnAsync(Child, original,
            Arg.Is<IReadOnlyDictionary<long, string?>>(d => d.Count == 1 && d[1] == null), Arg.Any<CancellationToken>());
    }

    /// <summary>An in-memory data column (row Id → value) with the same contract as the real service: a column-less field
    /// (formula, Report Link) can't be read or converted, and CreateFromValuesAsync needs it column-less.</summary>
    private sealed class FakeColumns : IFieldColumnConversionService
    {
        public Dictionary<long, object?> Values { get; private set; } = new();
        public bool HasColumn { get; private set; }
        public FieldTypeMetadata? Metadata { get; private set; }
        public int Previews { get; private set; }
        public int EncryptionChecks { get; private set; }

        public void Column(Dictionary<long, object?> values)
        {
            Values = values;
            HasColumn = true;
        }

        private void RequireColumn()
        {
            if (!HasColumn) throw new InvalidOperationException("The field has no column.");
        }

        public Task<ColumnConversionPreview> PreviewAsync(AppTable table, AppField field, Func<object?, ConvertedValue> convert, int sampleSize, CancellationToken ct = default)
        {
            RequireColumn();
            Previews++;
            foreach (var value in Values.Values) convert(value);
            return Task.FromResult(new ColumnConversionPreview(Values.Count, Values.Count(v => v.Value is not null), 0, []));
        }

        public Task<IReadOnlyList<object>> ReadDistinctValuesAsync(AppTable table, AppField field, int max, CancellationToken ct = default)
        {
            RequireColumn();
            return Task.FromResult<IReadOnlyList<object>>(Values.Values.Where(v => v is not null).Distinct().Take(max).ToList()!);
        }

        public Task<ColumnConversionResult> ConvertAsync(AppTable table, AppField field, FieldTypeMetadata metadata, Func<object?, ConvertedValue> convert, CancellationToken ct = default)
        {
            RequireColumn();
            int kept = 0, lost = 0;
            var next = new Dictionary<long, object?>();
            foreach (var (id, value) in Values)
            {
                var after = convert(value);
                if (after.Value is not null) kept++;
                else if (after.Lost) lost++;
                next[id] = after.Value;
            }
            Values = next;
            Metadata = metadata;
            return Task.FromResult(new ColumnConversionResult(next.Count, kept, lost, []));
        }

        public Task<ColumnConversionResult> CreateFromValuesAsync(AppTable table, AppField field, FieldTypeMetadata metadata, IReadOnlyDictionary<long, object?> valuesByRowId, CancellationToken ct = default)
        {
            if (HasColumn) throw new InvalidOperationException("The column already exists.");
            Values = valuesByRowId.ToDictionary(p => p.Key, p => p.Value);
            HasColumn = true;
            Metadata = metadata;
            return Task.FromResult(new ColumnConversionResult(Values.Count, Values.Count(p => p.Value is not null), 0, []));
        }

        public Task<ColumnConversionResult> DropAsync(AppTable table, AppField field, FieldTypeMetadata metadata, CancellationToken ct = default)
        {
            Values = new();
            HasColumn = false;
            Metadata = metadata;
            return Task.FromResult(new ColumnConversionResult(0, 0, 0, []));
        }

        public Task ApplyMetadataAsync(AppField field, FieldTypeMetadata metadata, CancellationToken ct = default)
        {
            Metadata = metadata;
            return Task.CompletedTask;
        }

        public Task<string?> GetEncryptionBlockerAsync(AppTable table, AppField field, string targetTypeCode, CancellationToken ct = default)
        {
            EncryptionChecks++;
            return Task.FromResult<string?>(null);
        }
    }
}
