using FluentAssertions;
using PowerBase.Application.Relationships;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Relationships.Commands.DeleteRelationship;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Relationships;

/// <summary>Deleting a relationship whose reference field was created with it: the reference is kept as a real field of the
/// parent key's type (a Date key gives a Date field) with the key value on every row, not deleted — whether or not it
/// holds data.</summary>
public class DeleteRelationshipRestoreTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IFieldTypeRepository _fieldTypeRepo = Substitute.For<IFieldTypeRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();

    private const long AppId = 10, ClientTableId = 170, SessionTableId = 171, RelId = 159;
    private const int TextTypeId = 1, DateTypeId = 10;

    private readonly AppTable _clients = new() { Id = ClientTableId, PublicId = Guid.NewGuid(), AppId = AppId, Name = "Clients", KeyFieldId = 2476 };
    private readonly AppTable _sessions = new() { Id = SessionTableId, PublicId = Guid.NewGuid(), AppId = AppId, Name = "Sessions" };
    private readonly AppField _clientName = new() { Id = 2476, Fid = 6, AppTableId = ClientTableId, Name = "Client Name", TypeCode = "Text", IsUnique = true };
    private readonly AppField _startDate = new()
    {
        Id = 2477, Fid = 8, AppTableId = ClientTableId, Name = "Start Date", TypeCode = "Date", IsUnique = true,
        Settings = """{"showMonthName":true}""",
    };
    private readonly AppField _reference = new()
    {
        Id = 2484, PublicId = Guid.NewGuid(), Fid = 7, AppTableId = SessionTableId, Name = "Related Client", TypeCode = "Reference",
        Settings = $$"""{"relationshipId":{{RelId}},"parentTableId":{{ClientTableId}},"originalFid":9}""",
    };
    private readonly AppField _original = new() { Id = 2505, PublicId = Guid.NewGuid(), Fid = 9, AppTableId = SessionTableId, Name = "Related Client (original)", TypeCode = "Text" };
    private readonly Relationship _rel;

    public DeleteRelationshipRestoreTests()
    {
        _rel = new Relationship
        {
            Id = RelId, PublicId = Guid.NewGuid(), AppId = AppId, ParentTableId = ClientTableId, ChildTableId = SessionTableId,
            ReferenceFieldId = _reference.Id, ReferenceFid = 7, ReferenceFieldIsExisting = false,
        };
        _relRepo.GetByPublicIdAsync(_rel.PublicId, Arg.Any<CancellationToken>()).Returns(_rel);
        _tableRepo.GetByIdAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(_clients);
        _tableRepo.GetByIdAsync(SessionTableId, Arg.Any<CancellationToken>()).Returns(_sessions);
        _fieldRepo.ListByTableAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { _clientName });
        _fieldRepo.ListByTableAsync(SessionTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { _reference, _original });
        _fieldTypeRepo.GetByCodeAsync("Text", Arg.Any<CancellationToken>()).Returns(new FieldType { Id = TextTypeId, Code = "Text" });
        _fieldTypeRepo.GetByCodeAsync("Date", Arg.Any<CancellationToken>()).Returns(new FieldType { Id = DateTypeId, Code = "Date" });
        _recordRepo.EncryptColumnTextsAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(ci => ci.ArgAt<IReadOnlyDictionary<long, string>>(2));
        _schemaEngine.RestoreColumnFromReferenceAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
    }

    private DeleteRelationshipCommandHandler Handler() => new(
        _tableRepo, _fieldRepo, _relRepo, _recordRepo, Substitute.For<IAuditRepository>(),
        fieldTypeRepo: _fieldTypeRepo, schemaEngine: _schemaEngine);

    private void GivenReferenceHoldsData() =>
        _recordRepo.HasAnyDataAsync(_sessions, _reference, Arg.Any<CancellationToken>()).Returns(true);

    private void GivenDateKey()
    {
        _clients.KeyFieldId = _startDate.Id;
        _fieldRepo.ListByTableAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { _clientName, _startDate });
    }

    private const int FormulaTextTypeId = 30;

    private void GivenFormulaConvertedToReference()
    {
        _rel.ReferenceFieldIsExisting = true;
        _reference.Settings = $$"""{"relationshipId":{{RelId}},"parentTableId":{{ClientTableId}},"originalTypeCode":"Formula_Text","originalSettings":"{\"formula\":\"[Name]\"}"}""";
        _reference.PhysicalColumnName = "f_7";
        _fieldTypeRepo.GetByCodeAsync("Formula_Text", Arg.Any<CancellationToken>()).Returns(new FieldType { Id = FormulaTextTypeId, Code = "Formula_Text" });
    }

    // Dropping the column first left a Reference field without its column whenever the type update after it failed: a ghost field
    // that breaks every read of the table (UAT, 10 Dec 2026). The type now goes back first; the column is dropped after.
    [Fact]
    public async Task Delete_ReferenceThatWasAFormula_PutsTheTypeBackBeforeDroppingTheColumn()
    {
        GivenFormulaConvertedToReference();

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        Received.InOrder(() =>
        {
            _fieldRepo.UpdateFieldTypeAsync(_reference.Id, FormulaTextTypeId, Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
            _schemaEngine.DropColumnIfExistsAsync(_sessions, Arg.Is<AppField>(f => f.Id == _reference.Id), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task Delete_ReferenceThatWasAFormula_TypeUpdateFails_ColumnIsNotDropped()
    {
        GivenFormulaConvertedToReference();
        _fieldRepo.UpdateFieldTypeAsync(_reference.Id, FormulaTextTypeId, Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new TimeoutException("db down"));

        var act = () => Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await act.Should().ThrowAsync<TimeoutException>();
        // The field is still a Reference, and it still has its column.
        await _schemaEngine.DidNotReceiveWithAnyArgs().DropColumnIfExistsAsync(default!, default!, default);
    }

    [Fact]
    public async Task Delete_ReferenceThatWasAFormula_ColumnDropFails_StillRestoresTheFormula()
    {
        GivenFormulaConvertedToReference();
        _schemaEngine.DropColumnIfExistsAsync(default!, default!, default).ReturnsForAnyArgs<Task>(_ => throw new InvalidOperationException("table busy"));

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _fieldRepo.Received(1).UpdateFieldTypeAsync(_reference.Id, FormulaTextTypeId, Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NewReferenceWithData_RewritesEveryRowAsKeyText_AndKeepsTheField()
    {
        GivenReferenceHoldsData();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Id"] = 1L, ["f_7"] = 1L, ["f_9"] = null },
                new Dictionary<string, object?> { ["Id"] = 2L, ["f_7"] = 3L, ["f_9"] = null },
                new Dictionary<string, object?> { ["Id"] = 3L, ["f_7"] = null, ["f_9"] = "Ronak" },   // matched no client on import
                new Dictionary<string, object?> { ["Id"] = 4L, ["f_7"] = null, ["f_9"] = null },
            });
        _recordRepo.GetRowsByIdsAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>>
            {
                [1] = new Dictionary<string, object?> { ["f_6"] = "Johnss" },
                [3] = new Dictionary<string, object?> { ["f_6"] = "Roman" },
            });

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _schemaEngine.Received(1).RestoreColumnFromReferenceAsync(
            _sessions,
            Arg.Is<AppField>(f => f.Id == _reference.Id && f.TypeCode == "Text"),
            Arg.Is<IReadOnlyDictionary<long, string>>(d =>
                d.Count == 3 && d[1] == "Johnss" && d[2] == "Roman" && d[3] == "Ronak"),
            Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).UpdateFieldTypeAsync(_reference.Id, TextTypeId, Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).DeleteAsync(_original.PublicId, SessionTableId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NewReferenceWithRecordIdKeyAndNoOriginalText_RevertsToNumber()
    {
        _clients.KeyFieldId = null;
        _reference.Settings = $$"""{"relationshipId":{{RelId}},"parentTableId":{{ClientTableId}}}""";
        GivenReferenceHoldsData();

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _fieldRepo.Received(1).RevertToNumberFieldAsync(_reference.Id, Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NewReferenceWithoutData_KeepsItAsTheKeyType()
    {
        GivenDateKey();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: false));

        await _schemaEngine.Received(1).RestoreColumnFromReferenceAsync(
            _sessions, Arg.Is<AppField>(f => f.Id == _reference.Id && f.TypeCode == "Date"),
            Arg.Is<IReadOnlyDictionary<long, string>>(d => d.Count == 0), Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).UpdateFieldTypeAsync(_reference.Id, DateTypeId, _startDate.Settings, Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).DeleteAsync(_original.PublicId, SessionTableId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NewReferenceWithDateKey_RebuildsItAsDateWithTheKeyDates()
    {
        GivenDateKey();
        GivenReferenceHoldsData();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Id"] = 1L, ["f_7"] = 1L, ["f_9"] = null },
                new Dictionary<string, object?> { ["Id"] = 2L, ["f_7"] = null, ["f_9"] = "2026-10-01" },   // matched no client on import
                new Dictionary<string, object?> { ["Id"] = 3L, ["f_7"] = null, ["f_9"] = null },
            });
        _recordRepo.GetRowsByIdsAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>>
            {
                [1] = new Dictionary<string, object?> { ["f_8"] = new DateTime(2026, 9, 16) },
            });

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _schemaEngine.Received(1).RestoreColumnFromReferenceAsync(
            _sessions,
            Arg.Is<AppField>(f => f.Id == _reference.Id && f.TypeCode == "Date" && f.FieldTypeId == DateTypeId),
            Arg.Is<IReadOnlyDictionary<long, string>>(d => d.Count == 2 && d[1] == "2026-09-16" && d[2] == "2026-10-01"),
            Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).UpdateFieldTypeAsync(_reference.Id, DateTypeId, _startDate.Settings, Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NewReferenceWithDateKeyAndNonDateOriginalText_RebuildsItAsText()
    {
        GivenDateKey();
        GivenReferenceHoldsData();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Id"] = 1L, ["f_7"] = 1L, ["f_9"] = null },
                new Dictionary<string, object?> { ["Id"] = 2L, ["f_7"] = null, ["f_9"] = "next week" },
            });
        _recordRepo.GetRowsByIdsAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>>
            {
                [1] = new Dictionary<string, object?> { ["f_8"] = new DateTime(2026, 9, 16) },
            });

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _schemaEngine.Received(1).RestoreColumnFromReferenceAsync(
            _sessions,
            Arg.Is<AppField>(f => f.Id == _reference.Id && f.TypeCode == "Text"),
            Arg.Is<IReadOnlyDictionary<long, string>>(d => d.Count == 2 && d[1] == "2026-09-16" && d[2] == "next week"),
            Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).UpdateFieldTypeAsync(_reference.Id, TextTypeId, null, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NewReferenceWhileItsTableIsDeleted_DeletesItWithoutRestoring()
    {
        GivenReferenceHoldsData();

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true, Restore: OriginalFieldRestore.None));

        await _fieldRepo.Received(1).DeleteAsync(_reference.PublicId, SessionTableId, Arg.Any<CancellationToken>());
        await _schemaEngine.DidNotReceiveWithAnyArgs().RestoreColumnFromReferenceAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Delete_NewReferenceThatCannotBeRebuilt_IsKeptAsNumber()
    {
        GivenReferenceHoldsData();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
        _schemaEngine.RestoreColumnFromReferenceAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);

        var act = () => Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await act.Should().NotThrowAsync();
        await _fieldRepo.Received(1).RevertToNumberFieldAsync(_reference.Id, Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_UniqueNewReference_Restored_RebuildsUniqueIndexOnRestoredColumn()
    {
        _reference.IsUnique = true;
        GivenReferenceHoldsData();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
        _schemaEngine.RestoreColumnFromReferenceAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _schemaEngine.Received(1).SetUniqueAsync(_sessions, Arg.Is<AppField>(f => f.Fid == _reference.Fid), true, Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_UniqueNewReference_IndexNotRebuilt_FieldIsStillKept()
    {
        _reference.IsUnique = true;
        GivenReferenceHoldsData();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
        _schemaEngine.RestoreColumnFromReferenceAsync(default!, default!, default!, default).ReturnsForAnyArgs(true);
        _schemaEngine.SetUniqueAsync(default!, default!, default, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("dup")));

        var act = () => Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await act.Should().NotThrowAsync();
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    // ── A calculated Reference's "(original)" field held only its formula's value: no orphan is left behind ───────────

    private static readonly string CalculatedSettings =
        $$"""{"relationshipId":{{RelId}},"parentTableId":{{ClientTableId}},"originalFid":9,"originalTypeCode":"Formula_Text","formulaExpression":"[fid_8|Client]","formulaResultType":"Text"}""";

    [Fact]
    public async Task Delete_CalculatedExistingReference_NotRestored_RevertsToNumber_AndDeletesItsOriginalField()
    {
        _rel.ReferenceFieldIsExisting = true;
        _reference.Settings = CalculatedSettings;

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true, Restore: OriginalFieldRestore.None));

        await _fieldRepo.Received(1).RevertToNumberFieldAsync(_reference.Id, Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).DeleteAsync(_original.PublicId, SessionTableId, Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_ConvertedTextReference_NotRestored_KeepsItsOriginalField()
    {
        // A Reference converted from a Text field: its "(original)" field holds text the user typed, so it is never removed here.
        _rel.ReferenceFieldIsExisting = true;
        _reference.Settings = $$"""{"relationshipId":{{RelId}},"parentTableId":{{ClientTableId}},"originalFid":9,"originalTypeCode":"Text"}""";

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true, Restore: OriginalFieldRestore.None));

        await _fieldRepo.Received(1).RevertToNumberFieldAsync(_reference.Id, Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_original.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_CalculatedNewReferenceThatCannotBeRebuilt_KeepsItAsNumber_AndDeletesItsOriginalField()
    {
        _reference.Settings = $$"""{"relationshipId":{{RelId}},"parentTableId":{{ClientTableId}},"originalFid":9,"formulaExpression":"[fid_8|Client]","formulaResultType":"Text"}""";
        GivenReferenceHoldsData();
        _recordRepo.ListAllRowsDecryptedAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
        _schemaEngine.RestoreColumnFromReferenceAsync(default!, default!, default!, default).ReturnsForAnyArgs(false);

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _fieldRepo.Received(1).RevertToNumberFieldAsync(_reference.Id, Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).DeleteAsync(_original.PublicId, SessionTableId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]   // a reference field the relationship created
    [InlineData(true, false)]    // an existing field the relationship took over
    [InlineData(true, true)]     // ... deleted without Force
    public async Task Delete_WhenReferenceIsUnlinked_KeepsTheFieldAsItIs(bool referenceFieldIsExisting, bool withoutForce)
    {
        // The reference field was converted to Text and holds "8" (a Client with Id 8 exists): plain data, not links.
        _reference.TypeCode = "Text";
        _rel.ReferenceFieldIsExisting = referenceFieldIsExisting;
        GivenReferenceHoldsData();

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: !withoutForce));

        await _fieldRepo.DidNotReceiveWithAnyArgs().RevertToNumberFieldAsync(default, default);
        await _fieldRepo.DidNotReceiveWithAnyArgs().UpdateFieldTypeAsync(default, default, default, default, default);
        await _schemaEngine.DidNotReceiveWithAnyArgs().RestoreColumnFromReferenceAsync(default!, default!, default!, default);
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_original.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _relRepo.Received(1).SoftDeleteAsync(_rel.PublicId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_WhenReferenceIsUnlinked_StripsTheStaleReservedSettingsKey_KeepsTheRest()
    {
        _reference.TypeCode = "Text";
        _reference.Settings = UnlinkedReferenceSettings.Attach("{\"maxLength\":50}", "{\"relationshipId\":" + RelId + ",\"originalFid\":9}");
        GivenReferenceHoldsData();

        await Handler().HandleAsync(new DeleteRelationshipCommand(_rel.PublicId, Force: true));

        await _fieldRepo.Received(1).UpdateSettingsAsync(_reference.Id,
            Arg.Is<string?>(j => j != null && j.Contains("maxLength") && !j.Contains("unlinkedReference")), Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().DeleteAsync(_reference.PublicId, Arg.Any<long>(), Arg.Any<CancellationToken>());
    }
}
