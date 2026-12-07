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

/// <summary>Switching a Reference between "chosen by the user" and "calculated by a formula": what it checks, what it saves
/// and which records it re-links.</summary>
public class UpdateReferenceFormulaCommandHandlerTests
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
    private string? _savedSettings;
    private IReadOnlyDictionary<long, long?>? _linked;

    private static string ReferenceSettingsJson(string? formula = null, string? type = null) =>
        RelationshipFieldFactory.Serialize(new ReferenceSettings
        {
            RelationshipId = RelId, ParentTableId = ParentTableId, ResultTypeCode = "Text", FormulaExpression = formula, FormulaResultType = type,
        });

    public UpdateReferenceFormulaCommandHandlerTests()
    {
        _reference = new AppField
        {
            Id = 100, Fid = 10, PublicId = Guid.NewGuid(), AppTableId = ChildTableId, Name = "Client Ref", TypeCode = "Reference",
            PhysicalColumnName = "f_10", Settings = ReferenceSettingsJson(),
        };
        _childFields =
        [
            new() { Id = 110, Fid = 11, AppTableId = ChildTableId, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_11" },
            new() { Id = 120, Fid = 12, AppTableId = ChildTableId, Name = "Calc", TypeCode = "Formula_Text", Settings = "{\"expression\":\"[Code]\"}" },
            _reference,
        ];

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
        _fieldRepo.GetByPublicIdAsync(_childFields[0].PublicId, Arg.Any<CancellationToken>()).Returns(_childFields[0]);
        _fieldRepo.UpdateAsync(_reference.PublicId, ChildTableId,
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Do<string?>(s => _savedSettings = s),
                Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>())
            .Returns(1);

        _recordRepo.SetReferenceColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<IReadOnlyDictionary<long, long?>>(), Arg.Any<CancellationToken>())
            .Returns(ci => { _linked = ci.Arg<IReadOnlyDictionary<long, long?>>(); return 2; });
    }

    private UpdateReferenceFormulaCommand Command(string? expression, string? targetTypeCode = null) =>
        new(_child.PublicId, _reference.PublicId, expression, TargetTypeCode: targetTypeCode);

    private ReferenceSettings Saved() =>
        JsonSerializer.Deserialize<ReferenceSettings>(_savedSettings!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private void Rows(params (long Id, string? Code)[] rows) =>
        _recordRepo.ListAllRowsDecryptedAsync(_child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(rows.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = r.Id, ["f_11"] = r.Code }).ToList());

    private void ParentHas(string key, long recordId) =>
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_6", Arg.Is<IReadOnlyCollection<object>>(v => v.Contains(key)), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { [key] = recordId });

    // ── To a calculated Reference ──

    [Fact]
    public async Task ToFormula_SavesItByFieldId_AndGivesEveryRecordItsParent()
    {
        Rows((1, "A"), (2, "B"), (3, "nobody"));
        _recordRepo.GetIdsByColumnValuesAsync(_parent, "f_6", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, long> { ["A"] = 10, ["B"] = 20 });

        var result = await _handler.HandleAsync(Command("[Code]"));

        result.IsCalculated.Should().BeTrue();
        result.RecordsChanged.Should().Be(2);   // what the repository reports
        var saved = Saved();
        saved.FormulaExpression.Should().Be("[fid_11|Code]");
        saved.FormulaResultType.Should().Be("Text");
        saved.RelationshipId.Should().Be(RelId);   // the relationship wiring is kept
        _linked.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 10, [2] = 20, [3] = null });
    }

    [Fact]
    public async Task ToFormula_AFormulaThatReadsAnotherCalculatedField_IsRefused_AndNothingChanges()
    {
        Rows((1, "A"));

        var act = () => _handler.HandleAsync(Command("[Calc]"));

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors.Should().ContainKey("expression");
        _savedSettings.Should().BeNull();
        await _recordRepo.DidNotReceive().SetReferenceColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<IReadOnlyDictionary<long, long?>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ToFormula_AFormulaThatReadsTheReferenceItself_IsRefused()
    {
        var act = () => _handler.HandleAsync(Command("[Client Ref]"));

        await act.Should().ThrowAsync<ValidationException>();
        _savedSettings.Should().BeNull();
    }

    [Fact]
    public async Task ToFormula_ABrokenFormula_IsRefused()
    {
        var act = () => _handler.HandleAsync(Command("[Code] &"));

        await act.Should().ThrowAsync<ValidationException>();
        _savedSettings.Should().BeNull();
    }

    [Fact]
    public async Task ToFormula_TheSameFormulaAgain_ChangesNothing()
    {
        _reference.Settings = ReferenceSettingsJson("[fid_11|Code]", "Text");

        var result = await _handler.HandleAsync(Command("[Code]"));

        result.IsCalculated.Should().BeTrue();
        result.RecordsChanged.Should().Be(0);
        _savedSettings.Should().BeNull();
        await _recordRepo.DidNotReceive().SetReferenceColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<IReadOnlyDictionary<long, long?>>(), Arg.Any<CancellationToken>());
    }

    // ── No target sent (the field page, not a Change Type hand-off) ──

    [Fact]
    public async Task NullTarget_KeepsSavedFittingType()
    {
        _parentFields[0].TypeCode = "Date";
        _childFields.Insert(0, new AppField { Id = 130, Fid = 13, AppTableId = ChildTableId, Name = "When", TypeCode = "DateTime", PhysicalColumnName = "f_13" });
        _reference.Settings = ReferenceSettingsJson("[fid_11|Code]", "DateTime");
        _recordRepo.ListAllRowsDecryptedAsync(_child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());

        await _handler.HandleAsync(Command("[When]"));

        Saved().FormulaResultType.Should().Be("DateTime");   // Date key: DateTime still fits, so it is kept
    }

    [Fact]
    public async Task NullTarget_SavedTypeNoLongerFits_UsesKeyType()
    {
        _parentFields[0].TypeCode = "Number";
        _childFields.Insert(0, new AppField { Id = 130, Fid = 13, AppTableId = ChildTableId, Name = "Amount", TypeCode = "Number", PhysicalColumnName = "f_13" });
        _reference.Settings = ReferenceSettingsJson("[fid_11|Code]", "Text");   // saved while the key was Text
        _recordRepo.ListAllRowsDecryptedAsync(_child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());

        await _handler.HandleAsync(Command("[Amount]"));

        Saved().FormulaResultType.Should().Be("Number");
    }

    // ── A blank formula ──

    [Theory]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task BlankExpression_IsRejected_WithChangeTypeHint(string? expression)
    {
        _reference.Settings = ReferenceSettingsJson("[fid_11|Code]", "Text");

        var act = () => _handler.HandleAsync(Command(expression));

        (await act.Should().ThrowAsync<ValidationException>()).Which.Errors["expression"].Single().Should().Be(
            "Write a formula. To pick the parent by hand again, change the field to a regular type with Change Type.");
        _savedSettings.Should().BeNull();
        await _recordRepo.DidNotReceive().SetReferenceColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<IReadOnlyDictionary<long, long?>>(), Arg.Any<CancellationToken>());
    }

    // ── Which field ──

    [Fact]
    public async Task AFieldThatIsNotAReference_IsNotFound()
    {
        var act = () => _handler.HandleAsync(new UpdateReferenceFormulaCommand(_child.PublicId, _childFields[0].PublicId, "[Code]"));

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
