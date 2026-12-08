using System.Data;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Commands.UpdateField;
using PowerBase.Application.Fields.Common;
using PowerBase.Application.Fields.Settings;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Fields;

/// <summary>
/// Quickbase's "Check existing entries for duplicate values" (shown under "Must be unique"). Ticked: values already saved that repeat
/// refuse Unique. Unticked: only new entries must be unique — the repeats stay, and no unique index is built over them.
/// </summary>
public class UpdateFieldCheckExistingDuplicatesTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IAppRolePermissionRepository _permRepo = Substitute.For<IAppRolePermissionRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();
    private readonly IFieldTypeRepository _fieldTypeRepo = Substitute.For<IFieldTypeRepository>();
    private readonly IMessagePublisher _messagePublisher = Substitute.For<IMessagePublisher>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IAzureSearchService _searchService = Substitute.For<IAzureSearchService>();
    private readonly IFieldVersionRepository _fieldVersionRepo = Substitute.For<IFieldVersionRepository>();
    private readonly ITenantUnitOfWork _uow = Substitute.For<ITenantUnitOfWork>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly FieldSettingsValidatorRegistry _settingsRegistry = new(Array.Empty<IFieldSettingsValidator>());

    private const long EmployeeTableId = 20;
    private readonly AppTable _table;

    public UpdateFieldCheckExistingDuplicatesTests()
    {
        _uow.Transaction.Returns((IDbTransaction?)null);
        _table = new AppTable { Id = EmployeeTableId, PublicId = Guid.NewGuid(), Name = "Employees" };
        _tableRepo.GetByPublicIdAsync(_table.PublicId, Arg.Any<CancellationToken>()).Returns(_table);
        _fieldRepo.LabelExistsInTableAsync(EmployeeTableId, Arg.Any<string>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(false);
        _relRepo.ListByTableAsync(EmployeeTableId, Arg.Any<CancellationToken>()).Returns(new List<Relationship>());
        _fieldRepo.UpdateAsync(
            Arg.Any<Guid>(), EmployeeTableId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>())
            .Returns(1);
    }

    private UpdateFieldCommandHandler MakeSut() => new(
        _tableRepo, _fieldRepo, _recordRepo, _auditRepo, _schemaEngine,
        new FieldSettingsGuard(_permRepo, _recordRepo, _settingsRegistry, _relRepo, _tableRepo),
        new FieldVersionService(_fieldVersionRepo, _queryContext),
        _uow, _fieldTypeRepo, _messagePublisher, _queryContext, _searchService, _relRepo);

    private AppField ArrangeField(bool isUnique, bool hasDuplicates)
    {
        var field = new AppField
        {
            Id = 109, Fid = 9, PublicId = Guid.NewGuid(), AppTableId = EmployeeTableId,
            Name = "Employee Code", Label = "Employee Code", TypeCode = "Text", IsUnique = isUnique,
        };
        _fieldRepo.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
        _recordRepo.HasDuplicatesAsync(_table, field, Arg.Any<CancellationToken>()).Returns(hasDuplicates);
        return field;
    }

    private UpdateFieldCommand Update(AppField field, bool isUnique, bool? checkExisting) => new(
        _table.PublicId, field.PublicId,
        Label: field.Label!, Description: null, IsRequired: false, DefaultValue: null,
        IsSearchable: true, IsSortable: false, IsFilterable: false, IsReportable: true, IsAuditable: false,
        IsUnique: isUnique, IsEncrypted: false, IsAutoFill: false,
        Settings: null, CommitMessage: "test", CheckExistingForDuplicates: checkExisting);

    private Task SavedAsync(bool isUnique) => _fieldRepo.Received(1).UpdateAsync(
        Arg.Any<Guid>(), EmployeeTableId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
        Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
        Arg.Is(isUnique), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>());

    [Theory]
    [InlineData(true)]
    [InlineData(null)]   // a caller that does not say (older clients, imports) keeps the strict check when Unique is turned on
    public async Task Handle_TurnUniqueOnWithCheckAndRepeats_IsRefused(bool? checkExisting)
    {
        var field = ArrangeField(isUnique: false, hasDuplicates: true);

        var act = () => MakeSut().HandleAsync(Update(field, isUnique: true, checkExisting));

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Errors.Should().ContainKey("IsUnique");
        ex.Which.Errors["IsUnique"].Single().Should().Contain("duplicate values already exist");
        await _schemaEngine.DidNotReceiveWithAnyArgs().SetUniqueAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task Handle_TurnUniqueOnWithoutCheckAndRepeats_IsSavedWithoutIndex()
    {
        var field = ArrangeField(isUnique: false, hasDuplicates: true);

        await MakeSut().HandleAsync(Update(field, isUnique: true, checkExisting: false));

        await SavedAsync(isUnique: true);
        await _schemaEngine.DidNotReceiveWithAnyArgs().SetUniqueAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task Handle_TurnUniqueOnWithoutCheckAndNoRepeats_BuildsIndex()
    {
        var field = ArrangeField(isUnique: false, hasDuplicates: false);

        await MakeSut().HandleAsync(Update(field, isUnique: true, checkExisting: false));

        await SavedAsync(isUnique: true);
        await _schemaEngine.Received(1).SetUniqueAsync(_table, field, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SaveUniqueFieldThatKeptRepeats_IsSavedWithoutIndex()
    {
        var field = ArrangeField(isUnique: true, hasDuplicates: true);

        await MakeSut().HandleAsync(Update(field, isUnique: true, checkExisting: null));

        await SavedAsync(isUnique: true);
        await _schemaEngine.DidNotReceiveWithAnyArgs().SetUniqueAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task Handle_SaveUniqueFieldAfterRepeatsAreFixed_BuildsIndex()
    {
        var field = ArrangeField(isUnique: true, hasDuplicates: false);

        await MakeSut().HandleAsync(Update(field, isUnique: true, checkExisting: false));

        await _schemaEngine.Received(1).SetUniqueAsync(_table, field, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_TurnUniqueOffOnFieldThatKeptRepeats_DropsIndexWithoutCheck()
    {
        var field = ArrangeField(isUnique: true, hasDuplicates: true);

        await MakeSut().HandleAsync(Update(field, isUnique: false, checkExisting: false));

        await SavedAsync(isUnique: false);
        await _schemaEngine.Received(1).SetUniqueAsync(_table, field, false, Arg.Any<CancellationToken>());
        await _recordRepo.DidNotReceiveWithAnyArgs().HasDuplicatesAsync(default!, default!, default);
    }
}
