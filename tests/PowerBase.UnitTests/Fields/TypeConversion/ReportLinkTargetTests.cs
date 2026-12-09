using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Settings;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>Any field becoming a Report Link: it has no column, so values are discarded and its settings come from the request.</summary>
public class ReportLinkTargetTests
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

    private static readonly App TheApp = new() { Id = 7, Name = "App", PublicId = Guid.NewGuid() };
    private static readonly AppTable Child = new() { Id = 1, AppId = 7, Name = "Child", PublicId = Guid.NewGuid() };
    private static readonly Guid TargetTable = Guid.NewGuid();
    private static readonly Guid MissingTable = Guid.NewGuid();
    private static readonly AppTable Parent = new() { Id = 2, AppId = 7, Name = "Parent", PublicId = TargetTable };
    private static readonly AppTable OtherAppTable = new() { Id = 5, AppId = 99, Name = "Other", PublicId = Guid.NewGuid() };
    private static readonly ReportLinkTargetDto Target = new(TargetTable, 6, null);

    public ReportLinkTargetTests()
    {
        _tables.GetByPublicIdAsync(Child.PublicId, Arg.Any<CancellationToken>()).Returns(Child);
        _tables.GetByIdAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(Child);
        _apps.GetByIdAsync(TheApp.Id, Arg.Any<CancellationToken>()).Returns(TheApp);
        _tables.GetByPublicIdAsync(TargetTable, Arg.Any<CancellationToken>()).Returns(Parent);
        _tables.GetByPublicIdAsync(OtherAppTable.PublicId, Arg.Any<CancellationToken>()).Returns(OtherAppTable);
        _tables.GetByPublicIdAsync(MissingTable, Arg.Any<CancellationToken>()).ThrowsAsync(new NotFoundException("Table", MissingTable));
        _rels.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.ListByChildTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.ListByParentTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _fields.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<AppField>());
        _fields.ListByTableAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AppField { Id = 900, AppTableId = Parent.Id, Fid = 6, Name = "code", TypeCode = "Text" },
            new AppField { Id = 901, AppTableId = Parent.Id, Fid = 7, Name = "gone", TypeCode = "Text", IsDeleted = true },
        });
        foreach (var code in new[] { "Text", "ReportLink", "Formula_Text" })
            _types.GetByCodeAsync(code, Arg.Any<CancellationToken>())
                .Returns(new FieldType { Id = code.Length, Code = code, SqlDataType = "NVARCHAR(MAX)" });
        _columns.GetEncryptionBlockerAsync(default!, default!, default!, default).ReturnsForAnyArgs((string?)null);
        _columns.DropAsync(default!, default!, default!, default).ReturnsForAnyArgs(new ColumnConversionResult(0, 0, 0, []));
        _columns.PreviewAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(new ColumnConversionPreview(3, 2, 0, []));
    }

    private static AppField TextField() => new()
    {
        Id = 100, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 20, Name = "t", Label = "Code", TypeCode = "Text",
    };

    private static AppField LookupField(long id = 100, int fid = 20) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = fid, Name = "lk", Label = "Parent name", TypeCode = "Lookup",
        Settings = """{"relationshipId":9,"referenceFid":6,"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"Text","resultTypeCode":"Text"}""",
    };

    private void Table(AppField field, params AppField[] others)
    {
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { field }.Concat(others).ToArray());
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
    }

    private FieldTypeChangeAnalyzer Analyzer() => new(_fields, _tables, _rels, new FormulaEngine(), _columns);

    private FieldTypeChangePlanner Planner() =>
        new(_apps, _tables, _fields, _types, _appUsers, _users, _records, _formulas, _projector, _columns, Analyzer());

    private ChangeFieldTypeCommandHandler Handler() => new(
        Planner(), Analyzer(), _columns, _fields, Substitute.For<ISchemaEngineService>(), _records,
        Substitute.For<IAzureSearchService>(), Substitute.For<IMessagePublisher>(), Substitute.For<IQueryContext>(),
        Substitute.For<IAuditRepository>(), relRepo: _rels, tableRepo: _tables);

    private Task<ChangeFieldTypeResultDto> Change(AppField field, ReportLinkTargetDto? target) =>
        Handler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, field.PublicId, "ReportLink", "make link", target));

    [Fact]
    public async Task ToReportLink_WithoutTarget_IsRejected()
    {
        var text = TextField();
        Table(text);

        var act = () => Change(text, null);

        var ex = (await act.Should().ThrowAsync<ValidationException>()).Which;
        ex.Errors["reportLinkTarget"].Should().Equal("Choose the table and field this report link matches.");
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task ToReportLink_DropsColumn_SavesValidatedSettings()
    {
        var text = TextField();
        Table(text, new AppField { Id = 101, AppTableId = Child.Id, Fid = 8, Name = "src", TypeCode = "Text" });

        await Change(text, new ReportLinkTargetDto(TargetTable, 6, 8));

        await _columns.Received(1).DropAsync(Child, text, Arg.Is<FieldTypeMetadata>(m =>
            m.TargetTypeCode == "ReportLink"
            && !m.IsUnique && !m.IsRequired && m.DefaultValue == null
            && m.Settings != null
            && new ReportLinkSettingsValidator().Validate(m.Settings).Count == 0
            && m.Settings.Contains(TargetTable.ToString(), StringComparison.OrdinalIgnoreCase)
            && m.Settings.Contains("\"targetFid\":6") && m.Settings.Contains("\"sourceFid\":8")
            // The grid builds the link's URL from the app, and labels it with the link text (else a bare value / id).
            && m.Settings.Contains($"\"targetAppPublicId\":\"{TheApp.PublicId}\"")
            && m.Settings.Contains("\"linkText\":\"Code\"")), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().ApplyMetadataAsync(default!, default!, default);
    }

    [Fact]
    public async Task ToReportLink_FromFormula_IsMetadataOnly()
    {
        var formula = new AppField
        {
            Id = 100, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 20, Name = "f", TypeCode = "Formula_Text",
            Settings = """{"expression":"1"}""",
        };
        Table(formula);

        await Change(formula, Target);

        await _columns.Received(1).ApplyMetadataAsync(formula,
            Arg.Is<FieldTypeMetadata>(m => m.TargetTypeCode == "ReportLink" && m.Settings != null), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task ToReportLink_FromLookup_IsMetadataOnly_AndReassignsTheProxy()
    {
        var lookup = LookupField();
        var next = LookupField(id: 105, fid: 25);
        next.PublicId = Guid.NewGuid();
        Table(lookup, next);
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = Child.Id, ReferenceFid = 6, ProxyFieldId = lookup.Id } });

        await Change(lookup, Target);

        await _columns.Received(1).ApplyMetadataAsync(lookup,
            Arg.Is<FieldTypeMetadata>(m => m.TargetTypeCode == "ReportLink"), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
        await _rels.Received(1).UpdateProxyFieldAsync(9, next.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ToReportLink_FromReference_UnlinksIt_EveryValueGone()
    {
        var reference = new AppField { Id = 103, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 6, Name = "ref", TypeCode = "Reference" };
        Table(reference);
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = Child.Id, ReferenceFid = 6, ReferenceFieldId = 103, DisplayKeyFieldId = 50 } });
        _fields.GetByIdInTableAsync(50, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 50, TypeCode = "Text" });
        _tables.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);
        var handler = new ChangeFieldTypeCommandHandler(
            Planner(), Analyzer(), _columns, _fields, Substitute.For<ISchemaEngineService>(), _records,
            Substitute.For<IAzureSearchService>(), Substitute.For<IMessagePublisher>(), Substitute.For<IQueryContext>(),
            Substitute.For<IAuditRepository>(), relRepo: _rels, tableRepo: _tables,
            linkConverter: new ReferenceLinkConverter(_columns, _records, _tables, _fields, _types));

        await handler.HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, reference.PublicId, "ReportLink", "make link", Target));

        // A Report Link has no column (exact Quickbase: every value blank); the field stays the relationship's (unlinked) reference.
        await _columns.Received(1).DropAsync(Child, reference,
            Arg.Is<FieldTypeMetadata>(m => m.TargetTypeCode == "ReportLink" && m.Settings != null && m.Settings.Contains("\"targetFid\":6")),
            Arg.Any<CancellationToken>());
        await _rels.DidNotReceiveWithAnyArgs().SoftDeleteAsync(default, default);
    }

    private ChangeFieldTypeCommandHandler LinkHandler() => new(
        Planner(), Analyzer(), _columns, _fields, Substitute.For<ISchemaEngineService>(), _records,
        Substitute.For<IAzureSearchService>(), Substitute.For<IMessagePublisher>(), Substitute.For<IQueryContext>(),
        Substitute.For<IAuditRepository>(), relRepo: _rels, tableRepo: _tables,
        linkConverter: new ReferenceLinkConverter(_columns, _records, _tables, _fields, _types));

    [Fact]
    public async Task ToReportLink_FromUnlinkedTextWithAColumn_DropsTheColumn()
    {
        // An unlinked reference (Text, holding data): the Report Link has no column, so the stored one goes (else it would stay behind).
        var unlinked = new AppField { Id = 103, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 6, Name = "ref", TypeCode = "Text" };
        Table(unlinked);
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = Child.Id, ReferenceFid = 6, ReferenceFieldId = 103, DisplayKeyFieldId = 50 } });
        _fields.GetByIdInTableAsync(50, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 50, TypeCode = "Text" });
        _tables.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);

        await LinkHandler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, unlinked.PublicId, "ReportLink", "make link", Target));

        await _columns.Received(1).DropAsync(Child, unlinked,
            Arg.Is<FieldTypeMetadata>(m => m.TargetTypeCode == "ReportLink"), Arg.Any<CancellationToken>());
        await _columns.DidNotReceiveWithAnyArgs().ApplyMetadataAsync(default!, default!, default);
    }

    [Fact]
    public async Task ToReportLink_FromUnlinkedFormula_IsMetadataOnly()
    {
        // No column to drop for a formula, even an unlinked one.
        var unlinked = new AppField
        {
            Id = 103, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 6, Name = "ref", TypeCode = "Formula_Text", Settings = """{"expression":"1"}""",
        };
        Table(unlinked);
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = Child.Id, ReferenceFid = 6, ReferenceFieldId = 103, DisplayKeyFieldId = 50 } });
        _fields.GetByIdInTableAsync(50, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 50, TypeCode = "Text" });
        _tables.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);

        await LinkHandler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, unlinked.PublicId, "ReportLink", "make link", Target));

        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
        await _columns.Received(1).ApplyMetadataAsync(unlinked, Arg.Is<FieldTypeMetadata>(m => m.TargetTypeCode == "ReportLink"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ToReportLink_FromLinkedReference_IsBlocked_WhenAGrandchildLookupReadsIt()
    {
        var reference = new AppField { Id = 103, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 6, Name = "ref", TypeCode = "Reference" };
        Table(reference);
        var grand = new AppTable { Id = 3, AppId = 7, Name = "Grand", PublicId = Guid.NewGuid() };
        _tables.GetByIdAsync(grand.Id, Arg.Any<CancellationToken>()).Returns(grand);
        _fields.ListByTableAsync(grand.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AppField
            {
                Id = 300, AppTableId = grand.Id, Fid = 30, Name = "lk", TypeCode = "Lookup",
                Settings = $$"""{"relationshipId":11,"referenceFid":5,"sourceTableId":{{Child.Id}},"sourceFid":6,"sourceTypeCode":"Reference","resultTypeCode":"Text"}""",
            },
        });
        _rels.ListByChildTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = Child.Id, ReferenceFid = 6, ReferenceFieldId = 103, DisplayKeyFieldId = 50 } });
        _rels.ListByParentTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 11, ParentTableId = Child.Id, ChildTableId = grand.Id, ReferenceFid = 5 } });
        _fields.GetByIdInTableAsync(50, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 50, TypeCode = "Text" });
        _tables.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);

        var act = () => LinkHandler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, reference.PublicId, "ReportLink", "make link", Target));

        var ex = (await act.Should().ThrowAsync<ConflictException>()).Which;
        ex.Message.Should().Contain("lookup(s) read this field");
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task ReportLink_ToReportLink_IsBlocked()
    {
        var link = new AppField
        {
            Id = 102, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 22, Name = "rl", TypeCode = "ReportLink",
            Settings = """{"targetTablePublicId":"x","targetFid":6}""",
        };
        Table(link);

        var act = () => Change(link, Target);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task ToReportLink_SourceFieldIsItself_IsRejected()
    {
        var text = TextField();
        Table(text);

        var act = () => Change(text, new ReportLinkTargetDto(TargetTable, 6, text.Fid));

        var ex = (await act.Should().ThrowAsync<ValidationException>()).Which;
        ex.Errors.Should().ContainKey("reportLinkTarget");
    }

    [Fact]
    public async Task ToReportLink_TargetTableMissing_IsRejected() =>
        await AssertRejected(new ReportLinkTargetDto(MissingTable, 6, null), "The report link's table doesn't exist in this app.");

    [Fact]
    public async Task ToReportLink_TargetTableInAnotherApp_IsRejected() =>
        await AssertRejected(new ReportLinkTargetDto(OtherAppTable.PublicId, 6, null), "The report link's table doesn't exist in this app.");

    [Theory]
    [InlineData(99)]   // no such field
    [InlineData(7)]    // deleted field
    public async Task ToReportLink_TargetFieldMissing_IsRejected(int fid) =>
        await AssertRejected(new ReportLinkTargetDto(TargetTable, fid, null), "The report link's matching field doesn't exist in that table.");

    [Fact]
    public async Task ToReportLink_SourceFieldMissing_IsRejected() =>
        await AssertRejected(new ReportLinkTargetDto(TargetTable, 6, 77), "The report link's field in this table doesn't exist.");

    private async Task AssertRejected(ReportLinkTargetDto target, string message)
    {
        var text = TextField();
        Table(text);

        var act = () => Change(text, target);

        var ex = (await act.Should().ThrowAsync<ValidationException>()).Which;
        ex.Errors["reportLinkTarget"].Should().Equal(message);
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task ToReportLink_WithDependentLookup_IsBlocked_NothingWritten()
    {
        var text = TextField();
        Table(text);
        var grandChild = new AppTable { Id = 3, AppId = 7, Name = "Grandchild" };
        _tables.GetByIdAsync(3, Arg.Any<CancellationToken>()).Returns(grandChild);
        _rels.ListByParentTableAsync(Child.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 11, ParentTableId = Child.Id, ChildTableId = 3, ReferenceFid = 7 } });
        _fields.ListByTableAsync(3, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AppField
            {
                Id = 300, AppTableId = 3, Fid = 30, Name = "lk2", TypeCode = "Lookup",
                Settings = """{"relationshipId":11,"referenceFid":7,"sourceTableId":1,"sourceFid":20,"sourceTypeCode":"Text","resultTypeCode":"Text"}""",
            },
        });

        var act = () => Change(text, Target);

        var ex = (await act.Should().ThrowAsync<ConflictException>()).Which;
        ex.Message.Should().Contain("1 lookup(s) read this field: change or remove them before it becomes a Report Link.");
        await _columns.DidNotReceiveWithAnyArgs().DropAsync(default!, default!, default!, default);
        await _fields.DidNotReceiveWithAnyArgs().UpdateSettingsAsync(default, default!, default);
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("Lookup")]
    public async Task Preview_ToReportLink_ShowsEveryValueBlank_NoCrash(string source)
    {
        var field = source == "Text" ? TextField() : LookupField();
        Table(field);

        var preview = await new PreviewFieldTypeChangeQueryHandler(Planner(), Analyzer(), _columns)
            .HandleAsync(new PreviewFieldTypeChangeQuery(Child.PublicId, field.PublicId, "ReportLink"));

        preview.CanChange.Should().BeTrue();
        preview.Kind.Should().Be(nameof(ConversionKind.ToReportLink));
        preview.DataLoss.Should().Be(nameof(DataLossLevel.Destructive));
        if (source == "Text")
        {
            preview.NonEmpty.Should().Be(2);
            preview.WillBecomeBlank.Should().Be(2);
        }
        preview.Warnings.Should().NotBeEmpty();
    }
}
