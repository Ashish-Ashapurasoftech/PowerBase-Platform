using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>Lookup / Summary / Report Link → a regular type: every live record's current value is kept as plain data.</summary>
public class ComputedFieldFreezeTests
{
    private readonly IAppRepository _apps = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tables = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();
    private readonly IFieldTypeRepository _types = Substitute.For<IFieldTypeRepository>();
    private readonly IAppUserRepository _appUsers = Substitute.For<IAppUserRepository>();
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IRecordRepository _records = Substitute.For<IRecordRepository>();
    private readonly IFormulaProjector _formulas = Substitute.For<IFormulaProjector>();
    private readonly IRelationalProjector _projector = Substitute.For<IRelationalProjector>();
    private readonly IFieldColumnConversionService _columns = Substitute.For<IFieldColumnConversionService>();
    private readonly IRelationshipRepository _rels = Substitute.For<IRelationshipRepository>();

    private static readonly App TheApp = new() { Id = 7, Name = "App" };
    private static readonly AppTable Child = new() { Id = 1, AppId = 7, Name = "Child", PublicId = Guid.NewGuid() };

    private IReadOnlyDictionary<long, object?>? _stored;

    public ComputedFieldFreezeTests()
    {
        _tables.GetByPublicIdAsync(Child.PublicId, Arg.Any<CancellationToken>()).Returns(Child);
        _tables.GetByIdAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(Child);
        _apps.GetByIdAsync(TheApp.Id, Arg.Any<CancellationToken>()).Returns(TheApp);
        _rels.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.ListByChildTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.ListByParentTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _fields.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<AppField>());
        foreach (var code in new[] { "Text", "Number", "Formula_Text", "SingleSelect" })
            _types.GetByCodeAsync(code, Arg.Any<CancellationToken>())
                .Returns(new FieldType { Id = code.Length, Code = code, SqlDataType = code == "Number" ? "DECIMAL(18,4)" : "NVARCHAR(MAX)" });
        _columns.GetEncryptionBlockerAsync(default!, default!, default!, default).ReturnsForAnyArgs((string?)null);
        _columns.CreateFromValuesAsync(default!, default!, default!, default!, default)
            .ReturnsForAnyArgs(ci =>
            {
                _stored = ci.ArgAt<IReadOnlyDictionary<long, object?>>(3);
                return new ColumnConversionResult(_stored.Count, _stored.Count(p => p.Value is not null), 0, []);
            });
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    private static AppField LookupField(string resultType = "Text", long id = 100, int fid = 20) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = fid, Name = "lk", Label = "Parent name", TypeCode = "Lookup",
        Settings = $$"""{"relationshipId":9,"referenceFid":6,"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"{{resultType}}","resultTypeCode":"{{resultType}}"}""",
    };

    private void Table(AppField field, params AppField[] others)
    {
        var all = new[] { field }.Concat(others).ToArray();
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(all);
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
    }

    private void Rows(params Dictionary<string, object?>[] rows) =>
        _records.ListAllRowsDecryptedAsync(Child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(rows.Cast<IReadOnlyDictionary<string, object?>>().ToList());

    private void Projected(params Dictionary<long, object?>[] perRow) =>
        _projector.ProjectAsync(Child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(perRow.Cast<IReadOnlyDictionary<long, object?>>().ToList());

    private FieldTypeChangeAnalyzer Analyzer() => new(_fields, _tables, _rels, new FormulaEngine(), _columns);

    private FieldTypeChangePlanner Planner() =>
        new(_apps, _tables, _fields, _types, _appUsers, _users, _records, _formulas, _projector, _columns, Analyzer());

    private ChangeFieldTypeCommandHandler Handler() => new(
        Planner(), Analyzer(), _columns, _fields, Substitute.For<ISchemaEngineService>(), _records,
        Substitute.For<IAzureSearchService>(), Substitute.For<IMessagePublisher>(), Substitute.For<IQueryContext>(),
        Substitute.For<IAuditRepository>(), relRepo: _rels);

    private Task<ChangeFieldTypeResultDto> Change(AppField field, string target) =>
        Handler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, field.PublicId, target, "freeze"));

    // ---- tests ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Lookup_ToText_StoresEveryLiveRecordsCurrentValue()
    {
        var lookup = LookupField();
        Table(lookup);
        Rows(new Dictionary<string, object?> { ["Id"] = 1L }, new Dictionary<string, object?> { ["Id"] = 2L });
        Projected(new Dictionary<long, object?> { [20] = "DA99 text 1" }, new Dictionary<long, object?> { [20] = null });

        await Change(lookup, "Text");

        _stored.Should().BeEquivalentTo(new Dictionary<long, object?> { [1] = "DA99 text 1", [2] = null });
        await _columns.Received(1).CreateFromValuesAsync(Child, lookup,
            Arg.Is<FieldTypeMetadata>(m => m.TargetTypeCode == "Text"), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().ApplyMetadataAsync(default!, default!, default);
    }

    [Fact]
    public async Task Summary_Count_NoChildren_FreezesZero()
    {
        var summary = new AppField
        {
            Id = 101, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 21, Name = "cnt", Label = "Children", TypeCode = "Summary",
            Settings = """{"relationshipId":9,"childTableId":3,"referenceFid":6,"function":"Count","resultTypeCode":"Number"}""",
        };
        Table(summary);
        Rows(new Dictionary<string, object?> { ["Id"] = 5L });
        Projected(new Dictionary<long, object?> { [21] = 0 });

        await Change(summary, "Number");

        _stored.Should().ContainKey(5);
        System.Convert.ToDecimal(_stored![5]).Should().Be(0m);
    }

    [Fact]
    public async Task ReportLink_DefaultLink_FreezesRecordId()
    {
        var link = new AppField
        {
            Id = 102, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 22, Name = "rl", Label = "Children", TypeCode = "ReportLink",
            Settings = """{"relationshipId":9,"targetTablePublicId":"x","targetFid":6}""",
        };
        Table(link);
        Rows(new Dictionary<string, object?> { ["Id"] = 12L });

        await Change(link, "Text");

        _stored.Should().BeEquivalentTo(new Dictionary<long, object?> { [12] = "12" });
    }

    [Fact]
    public async Task ReportLink_WithSourceField_FreezesThatFieldsValue()
    {
        var source = new AppField { Id = 7, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 8, Name = "code", TypeCode = "Text" };
        var link = new AppField
        {
            Id = 102, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 22, Name = "rl", Label = "Orders", TypeCode = "ReportLink",
            Settings = """{"targetTablePublicId":"x","targetFid":6,"sourceFid":8}""",
        };
        Table(link, source);
        Rows(new Dictionary<string, object?> { ["Id"] = 12L, ["f_8"] = "ABC-1" }, new Dictionary<string, object?> { ["Id"] = 13L, ["f_8"] = null });

        await Change(link, "Text");

        _stored.Should().BeEquivalentTo(new Dictionary<long, object?> { [12] = "ABC-1", [13] = null });
    }

    // The relationship projector hands a lookup its source's stored value (1000.25m for a Currency shown "$1,000.25");
    // only Combined Text summaries are display-formatted, and those are blocked.
    [Theory]
    [InlineData("Currency", 1000.25, 1000.25)]
    [InlineData("Percent", 115, 1.15)]   // Percent is stored whole: read as Percent (not Text) it is ÷100 as a Number
    public async Task Lookup_ToNumber_ConvertsFromTheLookupsValueType(string valueType, double projected, double expected)
    {
        var lookup = LookupField(valueType);
        Table(lookup);
        Rows(new Dictionary<string, object?> { ["Id"] = 1L });
        Projected(new Dictionary<long, object?> { [20] = (decimal)projected });

        await Change(lookup, "Number");

        System.Convert.ToDecimal(_stored![1]).Should().Be((decimal)expected);
    }

    // A lookup's values are read with its source field's settings: a Duration shown in Days becomes a number of days,
    // not of minutes (the lookup's own settings say nothing about the unit).
    [Fact]
    public async Task LookupOfDuration_ToNumber_UsesTheSourceFieldsDisplayUnit()
    {
        var lookup = LookupField("Duration");
        Table(lookup);
        _fields.GetByFidInTableAsync(2, 10, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 50, AppTableId = 2, Fid = 10, Name = "dur", TypeCode = "Duration", Settings = """{"display":"Days"}""" });
        Rows(new Dictionary<string, object?> { ["Id"] = 1L });
        Projected(new Dictionary<long, object?> { [20] = 4320L });

        var plan = await Planner().BuildAsync(Child.PublicId, lookup.PublicId, "Number", CancellationToken.None);
        plan.ConversionContext.SourceSettingsJson.Should().Be("""{"display":"Days"}""");

        await Change(lookup, "Number");

        System.Convert.ToDecimal(_stored![1]).Should().Be(3m);
    }

    [Fact]
    public async Task LookupWithUnknownValueType_IsBlocked_NothingWritten()
    {
        var lookup = LookupField();
        lookup.Settings = """{"relationshipId":9,"referenceFid":6,"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"Summary"}""";
        Table(lookup);

        var act = () => Change(lookup, "Text");

        var ex = (await act.Should().ThrowAsync<ValidationException>()).Which;
        ex.Errors["targetTypeCode"].Should().Equal("This lookup's value type is unknown; it can't change type.");
        await _columns.DidNotReceiveWithAnyArgs().CreateFromValuesAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task ConvertingTheProxyLookup_ReassignsTheProxy()
    {
        var lookup = LookupField();
        var next = LookupField(id: 105, fid: 25);
        next.PublicId = Guid.NewGuid();
        Table(lookup, next);
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = Child.Id, ReferenceFid = 6, ProxyFieldId = lookup.Id } });
        Rows(new Dictionary<string, object?> { ["Id"] = 1L });
        Projected(new Dictionary<long, object?> { [20] = "x" });

        await Change(lookup, "Text");

        await _rels.Received(1).UpdateProxyFieldAsync(9, next.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConvertingALookupThatOthersRead_RefreshesTheirSourceType()
    {
        var lookup = LookupField("Currency");
        Table(lookup);
        var converted = new AppField
        {
            Id = lookup.Id, PublicId = lookup.PublicId, AppTableId = Child.Id, Fid = 20, Name = "lk", Label = "Parent name", TypeCode = "Text",
        };
        _fields.GetByPublicIdAsync(lookup.PublicId, Arg.Any<CancellationToken>()).Returns(lookup, converted);

        var grandChild = new AppTable { Id = 3, AppId = 7, Name = "Grandchild" };
        _tables.GetByIdAsync(3, Arg.Any<CancellationToken>()).Returns(grandChild);
        _rels.ListByParentTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 11, ParentTableId = Child.Id, ChildTableId = 3, ReferenceFid = 7 } });
        _fields.ListByTableAsync(3, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AppField
            {
                Id = 300, AppTableId = 3, Fid = 30, Name = "lk2", TypeCode = "Lookup",
                Settings = """{"relationshipId":11,"referenceFid":7,"sourceTableId":1,"sourceFid":20,"sourceTypeCode":"Currency","resultTypeCode":"Currency"}""",
            },
        });
        Rows(new Dictionary<string, object?> { ["Id"] = 1L });
        Projected(new Dictionary<long, object?> { [20] = "$5.00" });

        await Change(lookup, "Text");

        await _fields.Received().UpdateSettingsAsync(300,
            Arg.Is<string>(s => ResultType(s) == "Text"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ComputedToFormula_WritesNoColumn_EmptyExpression()
    {
        var lookup = LookupField();
        Table(lookup);

        await Change(lookup, "Formula_Text");

        await _columns.Received(1).ApplyMetadataAsync(lookup,
            Arg.Is<FieldTypeMetadata>(m => m.Settings == null && m.TargetTypeCode == "Formula_Text"), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().CreateFromValuesAsync(default!, default!, default!, default!, default);
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
        await _records.DidNotReceiveWithAnyArgs().ListAllRowsDecryptedAsync(default!, default!, default);
    }

    [Fact]
    public async Task Preview_WarnsValuesKept_FieldLeavesRelationship_DeletedRecordsBlank()
    {
        var lookup = LookupField();
        Table(lookup);
        Rows(new Dictionary<string, object?> { ["Id"] = 1L }, new Dictionary<string, object?> { ["Id"] = 2L });
        Projected(new Dictionary<long, object?> { [20] = "Alpha" }, new Dictionary<long, object?> { [20] = null });

        var preview = await new PreviewFieldTypeChangeQueryHandler(Planner(), Analyzer(), _columns)
            .HandleAsync(new PreviewFieldTypeChangeQuery(Child.PublicId, lookup.PublicId, "Text"));

        preview.CanChange.Should().BeTrue();
        preview.Kind.Should().Be(nameof(ConversionKind.ComputedToScalar));
        preview.Warnings.Should().Contain("Current values are kept as plain data; the field leaves its relationship and no longer updates.");
        preview.Warnings.Should().Contain("Deleted records are not converted: if one is restored, this field is blank on it.");
        preview.TotalRecords.Should().Be(2);
        preview.NonEmpty.Should().Be(1);
        preview.Samples.Should().ContainSingle(s => s.RowId == 1 && s.Before == "Alpha" && s.After == "Alpha");
    }

    [Fact]
    public async Task Reference_ToFormula_IsRejectedUntilTheHandOffIsWired()
    {
        var reference = new AppField { Id = 103, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 6, Name = "ref", TypeCode = "Reference" };
        Table(reference);
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = Child.Id, ReferenceFid = 6, DisplayKeyFieldId = 50 } });
        _fields.GetByIdInTableAsync(50, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 50, TypeCode = "Text" });

        var act = () => Change(reference, "Formula_Text");

        var ex = (await act.Should().ThrowAsync<ValidationException>()).Which;
        ex.Errors["targetTypeCode"].Should().Equal("Write the formula on the field page. The type changes when the formula is saved.");
        await _columns.DidNotReceiveWithAnyArgs().ApplyMetadataAsync(default!, default!, default);
    }

    [Fact]
    public async Task Lookup_EncryptionCheck_TreatsTheSourceAsHavingNoColumn()
    {
        var lookup = LookupField();
        Table(lookup);

        await Analyzer().AnalyzeAsync(TheApp, Child, lookup, [lookup], "Number", null, CancellationToken.None);

        await _columns.Received(1).GetEncryptionBlockerAsync(Child,
            Arg.Is<AppField>(f => f.Id == lookup.Id && f.TypeCode != "Lookup"), "Number", Arg.Any<CancellationToken>());
    }

    private static string? ResultType(string json) =>
        JsonNode.Parse(json)!.AsObject().FirstOrDefault(p => string.Equals(p.Key, "resultTypeCode", StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>();
}
