using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Import.Commands.ImportAppFromPbl;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Services;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.UpdateReferenceFilter;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Import;

/// <summary>Quickbase "Conditional values" on a Reference: Sessions.Related Client Program offers only the Client Programs whose
/// "Preadmit Program" equals the session's "PreAdminMatch". Both are formulas in the CFTSS app (8 Dec feedback video).</summary>
public class ReferenceFilterImportTests
{
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly Guid _appPublicId = Guid.NewGuid();
    private readonly Guid _relPublicId = Guid.NewGuid();
    private string? _savedSettings;

    private const long SessionsId = 1, ProgramsId = 2;

    private PblSettingsApplier Applier()
    {
        var filterHandler = new UpdateReferenceFilterCommandHandler(
            _relRepo, _tableRepo, _fieldRepo, new RelationshipQueriesHandler(_appRepo, _tableRepo, _fieldRepo, _relRepo),
            Substitute.For<IAuditRepository>());
        return new PblSettingsApplier(_appRepo, _tableRepo, _fieldRepo, null!, null!, null!, null!, null!, _relRepo, filterHandler);
    }

    private void Arrange(string matchFieldType)
    {
        _appRepo.GetIdByPublicIdAsync(_appPublicId, Arg.Any<CancellationToken>()).Returns(10L);
        var sessions = new AppTable { Id = SessionsId, Name = "Sessions", AppId = 10 };
        var programs = new AppTable { Id = ProgramsId, Name = "Client Programs", AppId = 10 };
        _tableRepo.ListByAppAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppTable> { sessions, programs });
        _tableRepo.GetByIdAsync(SessionsId, Arg.Any<CancellationToken>()).Returns(sessions);
        _tableRepo.GetByIdAsync(ProgramsId, Arg.Any<CancellationToken>()).Returns(programs);

        var reference = new AppField { Id = 100, Fid = 699, Name = "Related Client Program", TypeCode = "Reference", Settings = "{\"relationshipId\":5,\"parentTableId\":2}" };
        var preAdminMatch = new AppField { Id = 101, Fid = 114, Name = "PreAdminMatch", TypeCode = "Formula_Text" };
        _fieldRepo.ListByTableAsync(SessionsId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { reference, preAdminMatch });
        _fieldRepo.ListByTableAsync(ProgramsId, Arg.Any<CancellationToken>()).Returns(new List<AppField>
        {
            new() { Id = 200, Fid = 3, Name = "Record ID#", TypeCode = "RecordId", IsSystem = true },
            new() { Id = 201, Fid = 40, Name = "Preadmit Program", TypeCode = matchFieldType },
        });
        _fieldRepo.When(r => r.UpdateSettingsAsync(100, Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(c => _savedSettings = c.ArgAt<string?>(1));

        var rel = new Relationship { Id = 5, PublicId = _relPublicId, ParentTableId = ProgramsId, ChildTableId = SessionsId, ReferenceFieldId = 100 };
        _relRepo.ListByTableAsync(SessionsId, Arg.Any<CancellationToken>()).Returns(new List<Relationship> { rel });
        _relRepo.GetByPublicIdAsync(_relPublicId, Arg.Any<CancellationToken>()).Returns(rel);
    }

    private PblDocument Document() => new()
    {
        Tables = [new PblTable { LogicalRef = "$Table_Sessions", Name = "Sessions" }, new PblTable { LogicalRef = "$Table_Programs", Name = "Client Programs" }],
        Relationships =
        [
            new PblRelationship
            {
                LogicalRef = "$Relationship_to_Sessions_4", ParentTableRef = "$Table_Programs", ChildTableRef = "$Table_Sessions",
                ReferenceFieldName = "Related Client Program", ReferenceFieldSourceId = 699,
                ReferenceFilterFormFieldName = "PreAdminMatch", ReferenceFilterParentFieldName = "Preadmit Program",
            },
        ],
    };

    [Fact]
    public async Task A_formula_match_field_is_imported_as_a_filter_tree_comparing_to_the_form_field()
    {
        Arrange("Formula_Text");

        await Applier().ApplyReferenceFiltersAsync(Document(), _appPublicId, [], CancellationToken.None);

        _savedSettings.Should().NotBeNull("the dependent dropdown must be set up, not skipped");
        var settings = FormulaTypeMapSettings(_savedSettings!);
        settings.FilterConditions.Should().BeNullOrEmpty();
        var condition = JsonDocument.Parse(settings.FilterTree!).RootElement.GetProperty("nodes")[0].GetProperty("condition");
        condition.GetProperty("fieldId").GetInt64().Should().Be(40);
        condition.GetProperty("operator").GetString().Should().Be("eq");
        condition.GetProperty("valueMode").GetString().Should().Be(ParentFieldScope.ValueMode);
        condition.GetProperty("valueFieldId").GetInt64().Should().Be(114);
        settings.FilterDisabled.Should().NotBe(true);
    }

    [Fact]
    public async Task A_stored_match_field_keeps_the_simple_condition()
    {
        Arrange("Text");

        await Applier().ApplyReferenceFiltersAsync(Document(), _appPublicId, [], CancellationToken.None);

        var settings = FormulaTypeMapSettings(_savedSettings!);
        settings.FilterTree.Should().BeNull();
        settings.FilterConditions.Should().ContainSingle().Which.ParentFid.Should().Be(40);
    }

    private static PowerBase.Domain.FieldSettings.ReferenceSettings FormulaTypeMapSettings(string json) =>
        PowerBase.Application.Formulas.FormulaTypeMap.ParseReferenceSettings(json)!;
}
