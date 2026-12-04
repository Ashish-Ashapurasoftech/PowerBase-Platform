using System.Data;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Fields.TypeConversion;

/// <summary>A Reference (normal or calculated) becoming a regular type that fits its parent's key: only the field's
/// settings change. The BIGINT column, every record's stored parent and the relationship stay as they are.</summary>
public class ReferenceRetypeApplierTests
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
    private readonly IFieldVersionRepository _versionRepo = Substitute.For<IFieldVersionRepository>();
    private readonly ITenantUnitOfWork _uow = Substitute.For<ITenantUnitOfWork>();
    private readonly IFieldReferenceIndexer _indexer = Substitute.For<IFieldReferenceIndexer>();
    private readonly IAuditRepository _audit = Substitute.For<IAuditRepository>();

    private static readonly App TheApp = new() { Id = 7, Name = "App", PublicId = Guid.NewGuid() };
    private static readonly AppTable Child = new() { Id = 1, AppId = 7, Name = "Child", PublicId = Guid.NewGuid() };
    private static readonly AppTable Parent = new() { Id = 2, AppId = 7, Name = "Parent", PublicId = Guid.NewGuid() };
    private static readonly Relationship Rel = new()
    {
        Id = 9, PublicId = Guid.NewGuid(), AppId = 7, ParentTableId = Parent.Id, ChildTableId = Child.Id, ReferenceFid = 20,
    };

    public ReferenceRetypeApplierTests()
    {
        _tables.GetByPublicIdAsync(Child.PublicId, Arg.Any<CancellationToken>()).Returns(Child);
        _tables.GetByIdAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(Child);
        _tables.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);
        _apps.GetByIdAsync(TheApp.Id, Arg.Any<CancellationToken>()).Returns(TheApp);
        _rels.ListByTableAsync(default, default).ReturnsForAnyArgs(new[] { Rel });
        _rels.ListByChildTableAsync(default, default).ReturnsForAnyArgs(new[] { Rel });
        _rels.ListByParentTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<Relationship>());
        _rels.GetByIdAsync(Rel.Id, Arg.Any<CancellationToken>()).Returns(Rel);
        _fields.ListByTableAsync(default, default).ReturnsForAnyArgs(Array.Empty<AppField>());
        _fields.UpdateAsync(default, default, default, default, default, default, default, default, default, default,
            default, default, default, default, default, default, default).ReturnsForAnyArgs(1);
        foreach (var code in new[] { "Reference", "Currency", "Number", "Rating" })
            _types.GetByCodeAsync(code, Arg.Any<CancellationToken>())
                .Returns(new FieldType { Id = code.Length, Code = code, SqlDataType = "BIGINT" });
        _columns.GetEncryptionBlockerAsync(default!, default!, default!, default).ReturnsForAnyArgs((string?)null);
        _versionRepo.GetNextVersionNumberAsync(default, default!, default).ReturnsForAnyArgs(2);
        _uow.Transaction.Returns(Substitute.For<IDbTransaction>());
    }

    private static AppField RefField(string? formula = null) => new()
    {
        Id = 100, PublicId = Guid.NewGuid(), AppTableId = Child.Id, Fid = 20, Name = "ref", Label = "Parent", TypeCode = "Reference",
        Settings = RelationshipFieldFactory.Serialize(new ReferenceSettings
        {
            RelationshipId = Rel.Id, ParentTableId = Parent.Id, ResultTypeCode = "Number",
            FormulaExpression = formula, FormulaResultType = formula is null ? null : "Number",
        }),
    };

    private void Table(AppField field)
    {
        _fields.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(new[] { field });
        _fields.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
    }

    private FieldTypeChangeAnalyzer Analyzer() => new(_fields, _tables, _rels, new FormulaEngine(), _columns);

    private FieldTypeChangePlanner Planner() =>
        new(_apps, _tables, _fields, _types, _appUsers, _users, _records, _formulas, _projector, _columns, Analyzer());

    private ChangeFieldTypeCommandHandler Handler() => new(
        Planner(), Analyzer(), _columns, _fields, Substitute.For<ISchemaEngineService>(), _records,
        Substitute.For<IAzureSearchService>(), Substitute.For<IMessagePublisher>(), Substitute.For<IQueryContext>(),
        _audit, _indexer, _rels, tableRepo: _tables,
        versionService: new FieldVersionService(_versionRepo, Substitute.For<IQueryContext>()), uow: _uow);

    private Task<ChangeFieldTypeResultDto> Change(AppField field, string commitMessage = "why") =>
        Handler().HandleAsync(new ChangeFieldTypeCommand(Child.PublicId, field.PublicId, "Currency", commitMessage));

    private async Task<FieldTypeChangePreviewDto> Preview(AppField field, string target = "Currency") =>
        await new PreviewFieldTypeChangeQueryHandler(Planner(), Analyzer(), _columns, _tables)
            .HandleAsync(new PreviewFieldTypeChangeQuery(Child.PublicId, field.PublicId, target));

    /// <summary>The settings JSON the field was saved with.</summary>
    private string? SavedSettings(AppField field)
    {
        var update = _fields.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IAppFieldRepository.UpdateAsync));
        update.GetArguments()[0].Should().Be(field.PublicId);
        return (string?)update.GetArguments()[14];
    }

    [Fact]
    public async Task Retype_SetsResultTypeCode_AndLeavesColumnAlone()
    {
        var field = RefField();
        Table(field);

        var result = await Change(field);

        var settings = System.Text.Json.JsonSerializer.Deserialize<ReferenceSettings>(SavedSettings(field)!, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        settings.ResultTypeCode.Should().Be("Currency");
        settings.RelationshipId.Should().Be(Rel.Id);
        settings.ParentTableId.Should().Be(Parent.Id);
        _columns.ReceivedCalls().Where(c => c.GetMethodInfo().Name != nameof(IFieldColumnConversionService.GetEncryptionBlockerAsync))
            .Should().BeEmpty();
        await _records.DidNotReceiveWithAnyArgs().SetReferenceColumnAsync(default!, default!, default!, default);
        result.OldTypeCode.Should().Be("Reference");
        result.NewTypeCode.Should().Be("Currency");
        await _indexer.Received(1).ReindexFieldAsync(field.PublicId, Arg.Any<CancellationToken>());
        await _indexer.Received(1).ReindexRelationshipAsync(Rel.PublicId, Arg.Any<CancellationToken>());
        await _uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Retype_OfCalculatedReference_DropsFormula_KeepsParents()
    {
        var field = RefField(formula: "1");
        Table(field);

        await Change(field);

        var settings = System.Text.Json.JsonSerializer.Deserialize<ReferenceSettings>(SavedSettings(field)!, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        settings.FormulaExpression.Should().BeNull();
        settings.FormulaResultType.Should().BeNull();
        settings.ResultTypeCode.Should().Be("Currency");
        await _records.DidNotReceiveWithAnyArgs().SetReferenceColumnAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Retype_WritesFieldVersion_WithCommitMessage()
    {
        var field = RefField();
        Table(field);

        await Change(field, "why");

        await _versionRepo.Received(1).InsertVersionAsync(
            Arg.Is<AppFieldVersion>(v => v.CommitMessage == "why" && v.AppFieldId == field.Id),
            Arg.Any<IReadOnlyList<FieldChangeEntry>>(), Arg.Any<IDbTransaction>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Preview_Retype_SaysRecordsStayLinked()
    {
        var field = RefField();
        Table(field);

        var preview = await Preview(field);

        preview.Warnings.Should().Contain("Records stay linked to Parent.");
        await _columns.DidNotReceiveWithAnyArgs().PreviewAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task Preview_Retype_OfCalculated_SaysFormulaIsRemoved()
    {
        var field = RefField(formula: "1");
        Table(field);

        var preview = await Preview(field);

        preview.Warnings.Should().Contain("The formula is removed. Each record keeps its current parent, and it can be picked by hand again.");
    }

    [Fact]
    public async Task Preview_Retype_DoesNotRunTheAnalyzer()
    {
        var field = RefField();
        Table(field);

        var preview = await Preview(field);

        // The analyzer is a sealed class; AnalyzeAsync is the only caller of the field-usage query and the encryption probe.
        await _fields.DidNotReceiveWithAnyArgs().GetFieldUsageAsync(default, default, default, default, default);
        await _columns.DidNotReceiveWithAnyArgs().GetEncryptionBlockerAsync(default!, default!, default!, default);
        preview.CanChange.Should().BeTrue();
        preview.Blockers.Should().BeEmpty();
        preview.LookupsUpdated.Should().BeEmpty();
        preview.SummariesUpdated.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Currency")]
    [InlineData("Rating")]
    public async Task Preview_Retype_OfUniqueReference_HasNoUniqueOffWarning(string target)
    {
        var field = RefField();
        field.IsUnique = true;
        field.IsRequired = true;
        field.DefaultValue = "5";
        Table(field);

        var preview = await Preview(field, target);

        // Apply keeps every flag, so the preview warns about nothing but the link.
        preview.Warnings.Should().Equal("Records stay linked to Parent.");
    }
}
