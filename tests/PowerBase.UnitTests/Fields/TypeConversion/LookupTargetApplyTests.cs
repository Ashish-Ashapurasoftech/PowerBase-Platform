using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>Change Type → Lookup: the request's target is checked, the field becomes a lookup in place (spec 2026-12-09 §5.3–5.5).</summary>
public class LookupTargetApplyTests
{
    private readonly IAppRepository _apps = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tables = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();
    private readonly IFieldTypeRepository _types = Substitute.For<IFieldTypeRepository>();
    private readonly IRecordRepository _records = Substitute.For<IRecordRepository>();
    private readonly IFieldColumnConversionService _columns = Substitute.For<IFieldColumnConversionService>();
    private readonly IRelationshipRepository _rels = Substitute.For<IRelationshipRepository>();
    private readonly IAuditRepository _audit = Substitute.For<IAuditRepository>();

    private static readonly App TheApp = new() { Id = 7, Name = "App", PublicId = Guid.NewGuid() };
    private static readonly AppTable Child = new() { Id = 1, AppId = 7, Name = "Employees", PublicId = Guid.NewGuid() };
    private static readonly AppTable Parent = new() { Id = 2, AppId = 7, Name = "Departments", PublicId = Guid.NewGuid() };
    private static readonly Relationship Rel = new()
    {
        Id = 50, PublicId = Guid.NewGuid(), AppId = 7, ParentTableId = Parent.Id, ChildTableId = Child.Id, ReferenceFieldId = 120, ReferenceFid = 20,
    };
    private static readonly LookupTargetDto Target = new(Rel.PublicId, 6);

    private readonly AppField _reference = new() { Id = 120, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 20, Name = "dept", TypeCode = "Reference" };
    private readonly List<AppField> _childFields = [];
    private readonly List<AppField> _parentFields =
    [
        new() { Id = 206, AppTableId = Parent.Id, Fid = 6, Name = "name", Label = "Dept Name", TypeCode = "Text" },
        new() { Id = 208, AppTableId = Parent.Id, Fid = 8, Name = "budget", TypeCode = "Number" },
        new() { Id = 209, AppTableId = Parent.Id, Fid = 9, Name = "old", TypeCode = "Text", IsDeleted = true },
        new() { Id = 210, AppTableId = Parent.Id, Fid = 10, Name = "staff", TypeCode = "ReportLink" },
    ];

    public LookupTargetApplyTests()
    {
        _apps.GetByIdAsync(TheApp.Id, Arg.Any<CancellationToken>()).Returns(TheApp);
        foreach (var t in new[] { Child, Parent })
        {
            _tables.GetByPublicIdAsync(t.PublicId, Arg.Any<CancellationToken>()).Returns(t);
            _tables.GetByIdAsync(t.Id, Arg.Any<CancellationToken>()).Returns(t);
        }
        _tables.ListByAppAsync(TheApp.Id, Arg.Any<CancellationToken>()).Returns(new[] { Child, Parent });
        _rels.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.ListByParentTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.ListByChildTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { Rel });
        _rels.ListByParentTableAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(new[] { Rel });
        _rels.GetByPublicIdAsync(Rel.PublicId, Arg.Any<CancellationToken>()).Returns(Rel);
        _fields.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<AppField>());
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(_ => _childFields.ToArray());
        _fields.ListByTableAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(_ => _parentFields.ToArray());
        foreach (var code in new[] { "Text", "Lookup", "Formula_Text" })
            _types.GetByCodeAsync(code, Arg.Any<CancellationToken>())
                .Returns(new FieldType { Id = code.Length, Code = code, SqlDataType = "NVARCHAR(MAX)" });
        _columns.GetEncryptionBlockerAsync(default!, default!, default!, default).ReturnsForAnyArgs((string?)null);
        _columns.DropAsync(default!, default!, default!, default).ReturnsForAnyArgs(new ColumnConversionResult(3, 0, 2, []));
        _columns.PreviewAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(new ColumnConversionPreview(3, 2, 2, [new ColumnConversionSample(1, "x", null)]));
    }

    private AppField Field(string typeCode = "Text", string? settings = null)
    {
        var field = new AppField
        {
            Id = 100, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 30, Name = "code", Label = "Code", TypeCode = typeCode,
            Settings = settings, IsUnique = true, IsRequired = true, DefaultValue = "x",
        };
        _childFields.Clear();
        _childFields.AddRange([field, _reference]);
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
        return field;
    }

    private LookupTargetBuilder Builder() => new(_rels, _tables, _fields);
    private FieldTypeChangeAnalyzer Analyzer() => new(_fields, _tables, _rels, new FormulaEngine(), _columns);

    private FieldTypeChangePlanner Planner() => new(_apps, _tables, _fields, _types, Substitute.For<IAppUserRepository>(),
        Substitute.For<IUserRepository>(), _records, Substitute.For<IFormulaProjector>(), Substitute.For<IRelationalProjector>(), _columns, Analyzer());

    private ChangeFieldTypeCommandHandler Handler() => new(
        Planner(), Analyzer(), _columns, _fields, Substitute.For<ISchemaEngineService>(), _records,
        Substitute.For<IAzureSearchService>(), Substitute.For<IMessagePublisher>(), Substitute.For<IQueryContext>(),
        _audit, relRepo: _rels, tableRepo: _tables);

    private Task<ChangeFieldTypeResultDto> Change(AppField field, LookupTargetDto? target) =>
        Handler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, field.PublicId, "Lookup", "make lookup", LookupTarget: target));

    private Task<FieldTypeChangePreviewDto> Preview(AppField field, LookupTargetDto? target) =>
        new PreviewFieldTypeChangeQueryHandler(Planner(), Analyzer(), _columns, _tables, _rels, _fields)
            .HandleAsync(new PreviewFieldTypeChangeQuery(Child.PublicId, field.PublicId, "Lookup", target));

    private async Task<string> BuildError(AppField field, LookupTargetDto? target)
    {
        var ex = (await FluentActions.Awaiting(() => Builder().BuildAsync(Child, field, target, default))
            .Should().ThrowAsync<ValidationException>()).Which;
        return ex.Errors["lookupTarget"].Single();
    }

    // ── The request's target ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Builder_RejectsAMissingTarget()
    {
        (await BuildError(Field(), null)).Should().Be("Choose the reference field and the field to look up.");
    }

    [Fact]
    public async Task Builder_RejectsARelationshipThisTableIsTheParentOf()
    {
        var other = new Relationship { Id = 60, PublicId = Guid.NewGuid(), ParentTableId = Child.Id, ChildTableId = Parent.Id, ReferenceFieldId = 1, ReferenceFid = 1 };
        _rels.GetByPublicIdAsync(other.PublicId, Arg.Any<CancellationToken>()).Returns(other);

        (await BuildError(Field(), new LookupTargetDto(other.PublicId, 6))).Should().Be("Choose a reference field on the Employees table.");
    }

    [Fact]
    public async Task Builder_RejectsAnUnlinkedRelationship()
    {
        var field = Field();
        _reference.TypeCode = "Text";

        (await BuildError(field, Target)).Should().Be(ReferenceLinkState.UnlinkedMessage);
    }

    [Fact]
    public async Task Builder_RejectsASourceOfAnotherType()
    {
        (await BuildError(Field(), new LookupTargetDto(Rel.PublicId, 8)))
            .Should().Be("'budget' holds Number values, but 'Code' holds Text values. Choose a field of the same type.");
    }

    [Theory]
    [InlineData(9)]
    [InlineData(99)]
    public async Task Builder_RejectsADeletedOrMissingSource(int fid)
    {
        (await BuildError(Field(), new LookupTargetDto(Rel.PublicId, fid)))
            .Should().Be($"Field {fid} was not found on the Departments table.");
    }

    [Fact]
    public async Task Builder_RejectsASourceWithNoValue()
    {
        (await BuildError(Field(), new LookupTargetDto(Rel.PublicId, 10))).Should().Be("'staff' has no value a lookup can show.");
    }

    [Fact]
    public async Task Builder_BuildsTheSameSettingsAsAddLookup()
    {
        var field = Field();

        var built = await Builder().BuildAsync(Child, field, Target, default);

        var s = FormulaTypeMap.ParseLookupSettings(built.SettingsJson)!;
        s.RelationshipId.Should().Be(Rel.Id);
        s.ReferenceFid.Should().Be(20);
        s.SourceTableId.Should().Be(Parent.Id);
        s.SourceFid.Should().Be(6);
        s.SourceTypeCode.Should().Be("Text");
        s.ResultTypeCode.Should().Be("Text");
        built.Parent.Should().Be(Parent);
        built.Source.Fid.Should().Be(6);
    }

    [Fact]
    public async Task Builder_RejectsASummaryWorkedOutFromTheField()
    {
        // Departments › Total = Sum of Employees › Code; Code looking Total up would read its own value.
        var field = Field("Number");
        _parentFields.Add(new AppField
        {
            Id = 213, AppTableId = Parent.Id, Fid = 13, Name = "total", Label = "Total", TypeCode = "Summary",
            Settings = JsonSerializer.Serialize(new { function = "Sum", childTableId = Child.Id, referenceFid = 20, targetFid = 30, targetTypeCode = "Number", resultTypeCode = "Number" }),
        });

        (await BuildError(field, new LookupTargetDto(Rel.PublicId, 13)))
            .Should().Be("'Total' is worked out from this field, so this field can't look it up.");
    }

    [Fact]
    public async Task Builder_AllowsASummaryOfAnotherField()
    {
        var field = Field("Number");
        _childFields.Add(new AppField { Id = 101, AppTableId = Child.Id, Fid = 31, Name = "hours", TypeCode = "Number" });
        _parentFields.Add(new AppField
        {
            Id = 213, AppTableId = Parent.Id, Fid = 13, Name = "total", Label = "Total", TypeCode = "Summary",
            Settings = JsonSerializer.Serialize(new { function = "Sum", childTableId = Child.Id, referenceFid = 20, targetFid = 31, targetTypeCode = "Number", resultTypeCode = "Number" }),
        });

        var built = await Builder().BuildAsync(Child, field, new LookupTargetDto(Rel.PublicId, 13), default);

        built.Source.Fid.Should().Be(13);
    }

    // ── Apply ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_AFormulaProxyOfAnotherRelationship_HandsTheRoleOn()
    {
        var field = Field("Formula_Text", """{"expression":"\"a\""}""");
        var other = new Relationship
        {
            Id = 51, PublicId = Guid.NewGuid(), ParentTableId = 9, ChildTableId = Child.Id, ReferenceFieldId = 121, ReferenceFid = 21, ProxyFieldId = field.Id,
        };
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { Rel, other });

        await Change(field, Target);

        await _rels.Received().UpdateProxyFieldAsync(other.Id, Arg.Is<long?>(id => id != field.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Apply_WithoutTarget_IsRejectedAndChangesNothing()
    {
        var field = Field();

        await FluentActions.Awaiting(() => Change(field, null)).Should().ThrowAsync<ValidationException>();
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
        await _columns.DidNotReceiveWithAnyArgs().ApplyMetadataAsync(default!, default!, default);
    }

    [Fact]
    public async Task Apply_StoredField_DropsItsColumn_AndBecomesALookup()
    {
        var field = Field();

        var result = await Change(field, Target);

        result.NewTypeCode.Should().Be("Lookup");
        await _columns.Received(1).DropAsync(Child, field, Arg.Is<FieldTypeMetadata>(m =>
            m.TargetTypeCode == "Lookup" && !m.IsUnique && !m.IsRequired && m.DefaultValue == null
            && FormulaTypeMap.ParseLookupSettings(m.Settings)!.SourceFid == 6
            && FormulaTypeMap.ParseLookupSettings(m.Settings)!.RelationshipId == Rel.Id), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().ApplyMetadataAsync(default!, default!, default);
    }

    [Fact]
    public async Task Apply_FormulaField_ChangesOnlyItsMetadata()
    {
        var field = Field("Formula_Text", """{"expression":"\"a\""}""");

        await Change(field, Target);

        await _columns.Received(1).ApplyMetadataAsync(field, Arg.Is<FieldTypeMetadata>(m => m.TargetTypeCode == "Lookup"), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Apply_WritesAnAuditEntry()
    {
        var field = Field();

        await Change(field, Target);

        await _audit.Received().LogActivityAsync(Arg.Any<string>(), Arg.Any<string>(), field.PublicId.ToString(),
            Arg.Is<string>(d => d.Contains("from Text to Lookup") && d.Contains("(Dept Name from Departments)")), Arg.Any<long?>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), Arg.Any<long?>(), Arg.Any<long?>());
    }

    // ── Analyzer ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Analyzer_DoesNotRunTheEncryptionCheck()
    {
        var field = Field();

        await Change(field, Target);

        await _columns.DidNotReceive().GetEncryptionBlockerAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), "Lookup", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Analyzer_Blocks_WhenAReportLinkMatchesOnTheField()
    {
        var field = Field();
        _parentFields.Add(new AppField
        {
            Id = 211, AppTableId = Parent.Id, Fid = 11, Name = "codes", TypeCode = "ReportLink",
            Settings = JsonSerializer.Serialize(new { targetTablePublicId = Child.PublicId.ToString(), targetFid = 30 }),
        });

        var preview = await Preview(field, Target);

        preview.Blockers.Should().Contain("1 report link(s) match on this field: change them before it becomes a lookup.");
    }

    [Fact]
    public async Task Analyzer_Blocks_WhenSummarised()
    {
        var field = Field();
        _parentFields.Add(new AppField
        {
            Id = 212, AppTableId = Parent.Id, Fid = 12, Name = "n", TypeCode = "Summary",
            Settings = JsonSerializer.Serialize(new { function = "Max", targetFid = 30, childTableId = Child.Id, referenceFid = 20 }),
        });

        (await Preview(field, Target)).CanChange.Should().BeFalse();
    }

    [Fact]
    public async Task Analyzer_Blocks_WhenLookupsReadingTheFieldWouldMakeTheChainTooLong()
    {
        var field = Field();
        // Employees › Code is read by a lookup 3 tables down (the longest chain allowed today); as a lookup itself it would be 4.
        long previous = Child.Id;
        var fid = 30;
        for (var i = 0; i < LookupChain.MaxLength; i++)
        {
            var tableId = 10 + i;
            var rel = new Relationship { Id = 70 + i, PublicId = Guid.NewGuid(), ParentTableId = previous, ChildTableId = tableId, ReferenceFieldId = 500 + i, ReferenceFid = 5 };
            _rels.ListByParentTableAsync(previous, Arg.Any<CancellationToken>()).Returns(new[] { rel });
            _tables.GetByIdAsync(tableId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = tableId, AppId = 7, Name = $"T{i}" });
            var lookup = new AppField
            {
                Id = 600 + i, AppTableId = tableId, Fid = 40, Name = $"lk{i}", TypeCode = "Lookup",
                Settings = JsonSerializer.Serialize(new { relationshipId = rel.Id, referenceFid = 5, sourceTableId = previous, sourceFid = fid, sourceTypeCode = "Text" }),
            };
            _fields.ListByTableAsync(tableId, Arg.Any<CancellationToken>()).Returns(new[] { lookup });
            previous = tableId;
            fid = 40;
        }
        _rels.ListByParentTableAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(new[] { Rel });

        var preview = await Preview(field, Target);

        preview.Blockers.Should().Contain(b => b.Contains("lookup chain"));
    }

    // ── Preview ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Preview_WithTarget_GivesTheWarning_AndNoNewValues()
    {
        var field = Field();

        var preview = await Preview(field, Target);

        preview.CanChange.Should().BeTrue();
        preview.Kind.Should().Be("ToLookup");
        preview.Warnings.Should().Contain(
            "Changing this field to a lookup replaces its values with each record's Dept Name from the Departments table, and the field " +
            "can no longer be edited. Its current values can't be brought back.");
        preview.Samples.Should().OnlyContain(s => s.After == null);
    }

    [Fact]
    public async Task Preview_WithoutTarget_AsksForIt()
    {
        var preview = await Preview(Field(), null);

        preview.CanChange.Should().BeFalse();
        preview.Blockers.Should().Contain("Choose the reference field and the field to look up.");
    }
}
