using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.CreateRelationship;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Relationships;

/// <summary>
/// A relationship is created in many separate writes. When one of them fails, CreateRelationship takes back what was already
/// written — the new reference field, the relationship row, an existing field's conversion — and records the failure in the
/// audit log, so a failed create never leaves a half-built relationship (a reference field with no relationship) behind.
/// </summary>
public class CreateRelationshipRollbackTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IFieldTypeRepository _fieldTypeRepo = Substitute.For<IFieldTypeRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();
    private readonly IFormRepository _formRepo = Substitute.For<IFormRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IFieldNameResolver _nameResolver = Substitute.For<IFieldNameResolver>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly CreateRelationshipCommandHandler _handler;

    private const long AppId = 10;
    private const long ClientsTableId = 6;    // parent
    private const long SessionsTableId = 77;  // child
    private const long NewRelId = 2;
    private const long NewFieldId = 99;
    private const int FormulaTypeId = 41;
    private const string FormulaSettings = "{\"expression\":\"[Client Text]\"}";
    private static readonly Guid AppPublicId = Guid.NewGuid();
    private static readonly Guid ClientsPublicId = Guid.NewGuid();
    private static readonly Guid SessionsPublicId = Guid.NewGuid();
    private static readonly Guid NewRelPublicId = Guid.NewGuid();

    private readonly AppTable _clients = new() { Id = ClientsTableId, PublicId = ClientsPublicId, AppId = AppId, Name = "Clients", KeyFieldId = 60 };
    private readonly List<AppField> _clientFields =
    [
        new() { Id = 3, Fid = 3, AppTableId = ClientsTableId, Name = "Record ID#", TypeCode = "Number", IsSystem = true, IsUnique = true },
        new() { Id = 60, Fid = 6, AppTableId = ClientsTableId, Name = "Client ID", TypeCode = "Text", IsUnique = true },
    ];
    private readonly List<AppField> _sessionFields =
    [
        new() { Id = 140, Fid = 14, AppTableId = SessionsTableId, Name = "Client Text", TypeCode = "Text" },
        new() { Id = 150, Fid = 16, AppTableId = SessionsTableId, Name = "ClientRefFormula", TypeCode = "Formula_Text",
            FieldTypeId = FormulaTypeId, Settings = FormulaSettings },
    ];

    public CreateRelationshipRollbackTests()
    {
        PowerBase.UnitTests.Common.AtomicFieldCreateStub.Install(_schemaEngine, _fieldRepo);
        var fieldFactory = new RelationshipFieldFactory(_fieldRepo, _fieldTypeRepo, _schemaEngine, _formRepo, _queryContext, _nameResolver);
        _handler = new CreateRelationshipCommandHandler(_tableRepo, _fieldRepo, _fieldTypeRepo, _relRepo, fieldFactory, _auditRepo, _appRepo,
            _schemaEngine, _recordRepo, Substitute.For<IFormulaProjector>(), Substitute.For<IRelationalProjector>());

        var sessions = new AppTable { Id = SessionsTableId, PublicId = SessionsPublicId, AppId = AppId, Name = "Sessions" };
        _tableRepo.GetByPublicIdAsync(ClientsPublicId, Arg.Any<CancellationToken>()).Returns(_clients);
        _tableRepo.GetByPublicIdAsync(SessionsPublicId, Arg.Any<CancellationToken>()).Returns(sessions);
        _tableRepo.GetByIdAsync(ClientsTableId, Arg.Any<CancellationToken>()).Returns(_clients);
        _tableRepo.GetByIdAsync(SessionsTableId, Arg.Any<CancellationToken>()).Returns(sessions);
        _appRepo.GetPublicIdByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(AppPublicId);
        _appRepo.GetByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(new App { Id = AppId });

        _fieldRepo.ListByTableAsync(ClientsTableId, Arg.Any<CancellationToken>()).Returns(_ => _clientFields);
        _fieldRepo.ListByTableAsync(SessionsTableId, Arg.Any<CancellationToken>()).Returns(_ => _sessionFields);
        _relRepo.ListByChildTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<Relationship>());
        _relRepo.ListByParentTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<Relationship>());

        _fieldTypeRepo.GetByCodeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new FieldType { Id = 1, Code = ci.Arg<string>() });
        _nameResolver.GenerateUniqueNameAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => "C_" + ci.ArgAt<string>(1).Replace(" ", ""));
        _fieldRepo.GetNextFidAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(15);
        _fieldRepo.LabelExistsInTableAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(false);
        _relRepo.CreateAsync(Arg.Any<Relationship>(), Arg.Any<CancellationToken>()).Returns((NewRelId, NewRelPublicId));
        _fieldRepo.CreateAsync(Arg.Any<AppField>(), Arg.Any<CancellationToken>()).Returns(_ => (NewFieldId, Guid.NewGuid()));
        _formRepo.ListByTableAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new List<Form>());
        _recordRepo.ListAllRowsDecryptedAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
    }

    private static CreateRelationshipCommand NewReference() => new(
        AppPublicId: AppPublicId, ParentTablePublicId: ClientsPublicId, ChildTablePublicId: SessionsPublicId,
        ReferenceFieldLabel: "Related Client 1", IsReferenceRequired: false, Lookups: [], Summaries: []);

    private static CreateRelationshipCommand ExistingReference(int fid) => new(
        AppPublicId: AppPublicId, ParentTablePublicId: ClientsPublicId, ChildTablePublicId: SessionsPublicId,
        ReferenceFieldLabel: null, IsReferenceRequired: false, Lookups: [], Summaries: [], ReferenceFieldFid: fid);

    /// <summary>Makes every field created on the parent (the report link, the "Add" link) fail.</summary>
    private void ParentFieldCreationFails() =>
        _fieldRepo.CreateAsync(Arg.Is<AppField>(f => f.AppTableId == ClientsTableId), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("parent field failed"));

    private Task FailureWasAudited() =>
        _auditRepo.Received(1).LogActivityAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<string>(d => d.StartsWith("Relationship create failed and was undone: Sessions → Clients")),
            Arg.Any<long?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<long?>(), Arg.Any<long?>());

    [Fact]
    public async Task NewReference_RelationshipRowFails_DeletesTheNewReferenceField()
    {
        _relRepo.CreateAsync(Arg.Any<Relationship>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("row failed"));

        var act = () => _handler.HandleAsync(NewReference());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("row failed");
        await _fieldRepo.Received(1).DeleteAsync(Arg.Any<Guid>(), SessionsTableId, Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>());
        await _relRepo.DidNotReceive().SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await FailureWasAudited();
    }

    [Fact]
    public async Task NewReference_FailsAfterTheRelationshipExists_DeletesTheFieldAndTheRelationship()
    {
        ParentFieldCreationFails();

        var act = () => _handler.HandleAsync(NewReference());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("parent field failed");
        await _fieldRepo.Received(1).DeleteAsync(Arg.Any<Guid>(), SessionsTableId, Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>());
        await _relRepo.Received(1).SoftDeleteAsync(NewRelPublicId, Arg.Any<CancellationToken>());
        await FailureWasAudited();
        await _auditRepo.DidNotReceive().LogActivityAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<string>(d => d.StartsWith("Relationship created")), Arg.Any<long?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<long?>(), Arg.Any<long?>());
    }

    [Fact]
    public async Task ExistingFormula_FailsAfterConversion_PutsTheFormulaBackAndRemovesItsColumn()
    {
        ParentFieldCreationFails();

        var act = () => _handler.HandleAsync(ExistingReference(16));   // ClientRefFormula (Formula - text) against Client ID (Text)

        await act.Should().ThrowAsync<InvalidOperationException>();
        await _fieldRepo.Received(1).UpdateFieldTypeAsync(150, FormulaTypeId, FormulaSettings, false, Arg.Any<CancellationToken>());
        await _schemaEngine.Received(1).DropColumnIfExistsAsync(Arg.Any<AppTable>(), Arg.Is<AppField>(f => f.Id == 150), Arg.Any<CancellationToken>());
        await _fieldRepo.Received().UpdatePhysicalColumnNameAsync(150, null!, Arg.Any<CancellationToken>());
        await _relRepo.Received(1).SoftDeleteAsync(NewRelPublicId, Arg.Any<CancellationToken>());
        // The formula itself is never deleted, only its hidden "(original)" helper field.
        await _fieldRepo.Received(1).DeleteAsync(Arg.Any<Guid>(), SessionsTableId, Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>());
        await FailureWasAudited();
    }

    [Fact]
    public async Task OneUndoStepFails_TheOthersStillRun_AndTheAuditNamesWhatWasNotUndone()
    {
        ParentFieldCreationFails();
        _relRepo.SoftDeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db down"));

        var act = () => _handler.HandleAsync(NewReference());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("parent field failed");   // the original error is reported
        await _fieldRepo.Received(1).DeleteAsync(Arg.Any<Guid>(), SessionsTableId, Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>());
        await _auditRepo.Received(1).LogActivityAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<string>(d => d.Contains("Not undone: delete the relationship: db down")),
            Arg.Any<long?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<long?>(), Arg.Any<long?>());
    }

    [Fact]
    public async Task RefusedBeforeAnythingIsWritten_UndoesNothing_AndAuditsNothing()
    {
        var act = () => _handler.HandleAsync(NewReference() with { ReferenceFieldLabel = " " });

        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.ValidationException>();
        await _fieldRepo.DidNotReceive().DeleteAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>());
        await _auditRepo.DidNotReceive().LogActivityAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<long?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<long?>(), Arg.Any<long?>());
    }
}
