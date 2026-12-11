using System.Data;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Import.Commands.ImportAppFromPbl;
using PowerBase.Application.Import.FormulaTranslation;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using PowerBase.Application.Import.Services;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.UpdateReferenceFormula;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>Quickbase reference fields whose value is a formula (CFTSS: CurrentUser = User(), GeneralSettings = 1, RecordID = [Record ID#]) are
/// imported as PowerBase calculated References; formula fields that are only comments keep their comments with a blank result.</summary>
public class ReferenceFormulaImportTests
{
    // ── Converter ──

    private const string App = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Settings:
                Type: QB::Table
                Properties:
                  Name: Settings
                Fields:
                  $Field_Name:
                    Type: QB::Field::Text
                    Id: 6
                    Properties:
                      Label: Name
              $Table_Sessions:
                Type: QB::Table
                Properties:
                  Name: Sessions
                Fields:
                  $Field_GeneralSettings:
                    Type: QB::Field::Reference
                    Id: 48
                    Properties:
                      Label: GeneralSettings
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Settings
                        DisplayType: QB::Field::Numeric::Formula
                      Formula: |-
                        1
                  $Field_Picked:
                    Type: QB::Field::Reference
                    Id: 49
                    Properties:
                      Label: Picked Setting
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Settings_2
                  $Field_Commented:
                    Type: QB::Field::Reference
                    Id: 50
                    Properties:
                      Label: Old Setting
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Settings_3
                        DisplayType: QB::Field::Numeric::Formula
                      Formula: |-
                        // [Record ID#]
                  $Field_DuplicateChecker:
                    Type: QB::Field::Checkbox::Formula
                    Id: 300
                    Properties:
                      Label: DuplicateChecker
                      Formula: |-
                        //var text QUERY = "{299.EX.'" & [Session ID] & "'}";

                        //If([Session ID]="",false,true)
                Relationships:
                  $Relationship_to_Settings:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_Settings
                  $Relationship_to_Settings_2:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_Settings
                  $Relationship_to_Settings_3:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_Settings
        """;

    private static QblConversionResult Convert() => QblToPblConverter.Convert(QblSerializer.Deserialize(App));

    [Fact]
    public void Convert_ReferenceWithAFormula_CarriesTheFormulaAndItsResultType()
    {
        var rels = Convert().Document.Relationships;

        var calculated = rels.Single(r => r.ReferenceFieldName == "GeneralSettings");
        calculated.ReferenceFormula.Should().Be("1");
        calculated.ReferenceFormulaResultType.Should().Be("Number");
        rels.Single(r => r.ReferenceFieldName == "Picked Setting").ReferenceFormula.Should().BeNull();
    }

    [Fact]
    public void Convert_ReferenceFormulaWithOnlyComments_KeepsTheCommentsAndStaysBlank()
    {
        var result = Convert();
        var rel = result.Document.Relationships.Single(r => r.ReferenceFieldName == "Old Setting");

        rel.ReferenceFormula.Should().Be("// [Record ID#]\nToNumber(\"\")");
        result.Issues.Should().Contain(i => i.Code == "QBL_EMPTY_FORMULA" && i.Message.Contains("Old Setting"));
    }

    [Fact]
    public void Convert_FormulaFieldWithOnlyComments_KeepsTheCommentsWithABlankResultLast()
    {
        var field = Convert().Document.Tables.Single(t => t.Name == "Sessions").Fields.Single(f => f.Name == "DuplicateChecker");

        field.FormulaExpression!.Replace("\r", "").Should().Be(
            "//var text QUERY = \"{299.EX.'\" & [Session ID] & \"'}\";\n\n//If([Session ID]=\"\",false,true)\nfalse");
    }

    [Fact]
    public void Translate_CommentedFormulaWithBlankResult_IsAcceptedWithItsCommentsUntouched()
    {
        var fields = new List<AppField> { new() { Id = 1, Fid = 3, Name = "Record ID#", TypeCode = "RecordId", IsSystem = true } };
        var expression = QblToPblConverter.WithBlankResult("//If([Session ID]=\"\",false,true)", "false");

        var translation = new FormulaTranslator(new FormulaEngine()).Translate("Bool", expression, fields);

        translation.Status.Should().NotBe(FormulaTranslationStatus.NeedsManualReview, string.Join("; ", translation.Diagnostics));
        JsonDocument.Parse(translation.SettingsJson!).RootElement.GetProperty("expression").GetString()
            .Should().Contain("//If([Session ID]=\"\",false,true)").And.EndWith("false");
    }

    // ── Import step ──

    private const long AppId = 9, ChildTableId = 77, ParentTableId = 5, RelId = 1;
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly ITenantUnitOfWork _uow = Substitute.For<ITenantUnitOfWork>();
    private readonly Guid _appPublicId = Guid.NewGuid();
    private readonly AppTable _child = new() { Id = ChildTableId, AppId = AppId, PublicId = Guid.NewGuid(), Name = "Sessions" };
    private readonly AppTable _parent = new() { Id = ParentTableId, AppId = AppId, PublicId = Guid.NewGuid(), Name = "Settings" };
    private readonly AppField _reference;
    private readonly List<AppField> _childFields;
    private string? _savedSettings;

    public ReferenceFormulaImportTests()
    {
        _reference = new AppField
        {
            Id = 100, Fid = 48, PublicId = Guid.NewGuid(), AppTableId = ChildTableId, Name = "GeneralSettings", TypeCode = "Reference", PhysicalColumnName = "f_48",
            Settings = RelationshipFieldFactory.Serialize(new ReferenceSettings { RelationshipId = RelId, ParentTableId = ParentTableId, ResultTypeCode = "Number" }),
        };
        _childFields =
        [
            new() { Id = 101, Fid = 3, AppTableId = ChildTableId, Name = "Record ID#", TypeCode = "RecordId", IsSystem = true },
            new() { Id = 102, Fid = 20, AppTableId = ChildTableId, Name = "Program Lookup", TypeCode = "Lookup" },
            _reference,
        ];

        _uow.Transaction.Returns((IDbTransaction?)null);
        _appRepo.GetIdByPublicIdAsync(_appPublicId, Arg.Any<CancellationToken>()).Returns(AppId);
        _tableRepo.ListByAppAsync(AppId, Arg.Any<CancellationToken>()).Returns(new List<AppTable> { _child, _parent });
        _tableRepo.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        _tableRepo.GetByPublicIdAsync(_child.PublicId, Arg.Any<CancellationToken>()).Returns(_child);
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parent);
        _tableRepo.GetByIdAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(_child);
        _fieldRepo.ListByTableAsync(ChildTableId, Arg.Any<CancellationToken>()).Returns(_childFields);
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField>
        {
            new() { Id = 200, Fid = 3, AppTableId = ParentTableId, Name = "Record ID#", TypeCode = "RecordId", IsSystem = true },
        });
        _fieldRepo.GetByPublicIdAsync(_reference.PublicId, Arg.Any<CancellationToken>()).Returns(_reference);
        _fieldRepo.UpdateAsync(_reference.PublicId, ChildTableId,
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Do<string?>(s => _savedSettings = s),
                Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>())
            .Returns(1);
        _relRepo.GetByIdAsync(RelId, Arg.Any<CancellationToken>()).Returns(
            new Relationship { Id = RelId, PublicId = Guid.NewGuid(), ParentTableId = ParentTableId, ChildTableId = ChildTableId, ReferenceFieldId = 100, ReferenceFid = 48 });
        _recordRepo.ListAllRowsDecryptedAsync(_child, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>());
    }

    private PblSettingsApplier Applier()
    {
        var formulaHandler = new UpdateReferenceFormulaCommandHandler(_relRepo, _tableRepo, _fieldRepo, _recordRepo, new FormulaEngine(),
            new FieldVersionService(Substitute.For<IFieldVersionRepository>(), Substitute.For<IQueryContext>()), _uow, Substitute.For<IAuditRepository>());
        return new PblSettingsApplier(_appRepo, _tableRepo, _fieldRepo, null!, null!, null!, null!, new FormulaTranslator(new FormulaEngine()),
            _relRepo, null!, formulaHandler);
    }

    private static PblDocument Document(string formula, string resultType = "Number") => new()
    {
        Tables = [new PblTable { LogicalRef = "$Table_Sessions", Name = "Sessions" }, new PblTable { LogicalRef = "$Table_Settings", Name = "Settings" }],
        Relationships =
        [
            new PblRelationship
            {
                LogicalRef = "$Relationship_to_Settings", ParentTableRef = "$Table_Settings", ChildTableRef = "$Table_Sessions",
                ReferenceFieldName = "GeneralSettings", ReferenceFieldSourceId = 48, ReferenceFormula = formula, ReferenceFormulaResultType = resultType,
            },
        ],
    };

    private ReferenceSettings Saved() =>
        JsonSerializer.Deserialize<ReferenceSettings>(_savedSettings!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Fact]
    public async Task ApplyReferenceFormulas_MakesTheReferenceCalculated()
    {
        var skipped = new List<ImportSkippedItem>();

        await Applier().ApplyReferenceFormulasAsync(Document("1"), _appPublicId, skipped, CancellationToken.None);

        skipped.Should().BeEmpty();
        Saved().FormulaExpression.Should().Be("1");
        Saved().FormulaResultType.Should().Be("Number");
        Saved().RelationshipId.Should().Be(RelId);
    }

    [Fact]
    public async Task ApplyReferenceFormulas_FormulaPowerBaseRefuses_IsReportedAndTheReferenceStaysPicked()
    {
        var skipped = new List<ImportSkippedItem>();

        await Applier().ApplyReferenceFormulasAsync(Document("ToNumber([Program Lookup])"), _appPublicId, skipped, CancellationToken.None);

        _savedSettings.Should().BeNull();
        skipped.Should().ContainSingle().Which.Reason.Should().Contain("Reference formula not applied").And.Contain("ToNumber([Program Lookup])");
    }
}
