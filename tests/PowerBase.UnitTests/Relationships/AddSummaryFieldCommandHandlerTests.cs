using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Commands.AddSummaryField;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.UnitTests.Relationships;

/// <summary>What AddSummaryField validates and — for valid requests — exactly what it saves
/// into the new Summary field's settings.</summary>
public class AddSummaryFieldCommandHandlerTests
{
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IFieldTypeRepository _fieldTypeRepo = Substitute.For<IFieldTypeRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();
    private readonly IFormRepository _formRepo = Substitute.For<IFormRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IFieldNameResolver _nameResolver = Substitute.For<IFieldNameResolver>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();

    private readonly AddSummaryFieldCommandHandler _handler;
    private AppField? _created;

    private const long ClientTableId = 5;
    private const long TaskTableId = 77;
    private static readonly Guid RelPublicId = Guid.NewGuid();

    // Task fields: Title (Text, fid 5), Amount (Currency, fid 6), Due Date (Date, fid 7), Days Left (formula, fid 8).
    private readonly List<AppField> TaskFields =
    [
        new() { Id = 50, Fid = 5, AppTableId = TaskTableId, Name = "Title", TypeCode = "Text" },
        new() { Id = 60, Fid = 6, AppTableId = TaskTableId, Name = "Amount", TypeCode = "Currency" },
        new() { Id = 70, Fid = 7, AppTableId = TaskTableId, Name = "Due Date", TypeCode = "Date" },
        new() { Id = 80, Fid = 8, AppTableId = TaskTableId, Name = "Days Left", TypeCode = "Formula_Number" },
        new() { Id = 100, Fid = 10, AppTableId = TaskTableId, Name = "Client", TypeCode = "Reference" },
    ];

    public AddSummaryFieldCommandHandlerTests()
    {
        var fieldFactory = new RelationshipFieldFactory(_fieldRepo, _fieldTypeRepo, _schemaEngine, _formRepo, _queryContext, _nameResolver);
        var queries = new RelationshipQueriesHandler(_appRepo, _tableRepo, _fieldRepo, _relRepo);
        _handler = new AddSummaryFieldCommandHandler(_relRepo, _tableRepo, _fieldRepo, fieldFactory, queries, _auditRepo, _appRepo);
        _appRepo.GetByIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(ci => new App { Id = ci.Arg<long>() });

        var rel = new Relationship { Id = 1, PublicId = RelPublicId, ParentTableId = ClientTableId, ChildTableId = TaskTableId, ReferenceFid = 10 };
        _relRepo.GetByPublicIdAsync(RelPublicId, Arg.Any<CancellationToken>()).Returns(rel);
        _tableRepo.GetByIdAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = ClientTableId, PublicId = Guid.NewGuid(), Name = "Client" });
        _tableRepo.GetByIdAsync(TaskTableId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = TaskTableId, PublicId = Guid.NewGuid(), Name = "Task" });
        _fieldRepo.ListByTableAsync(TaskTableId, Arg.Any<CancellationToken>()).Returns(TaskFields);
        _fieldRepo.ListByTableAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        _fieldTypeRepo.GetByCodeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new FieldType { Id = 1, Code = ci.Arg<string>() });
        _nameResolver.GenerateUniqueNameAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<string>(1));
        _fieldRepo.GetNextFidAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(30);
        _fieldRepo.LabelExistsInTableAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(false);
        _fieldRepo.CreateAsync(Arg.Do<AppField>(f => _created = f), Arg.Any<CancellationToken>()).Returns((300L, Guid.NewGuid()));
        _formRepo.ListByTableAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new List<Form>());
    }

    private static AddSummaryFieldCommand Command(string function, int? targetFid, FilterGroup? criteria = null,
        CombinedTextOptions? combinedText = null, string label = "My summary") =>
        new(RelPublicId, label, function, targetFid, criteria, combinedText);

    /// <summary>The settings JSON exactly as the handler would store it, read back independently.</summary>
    private SummarySettings SavedSettings() =>
        JsonSerializer.Deserialize<SummarySettings>(_created!.Settings!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    // ── Validation ──

    [Fact]
    public async Task Handle_EmptyLabel_ThrowsValidation_AndCreatesNothing()
    {
        await FluentActions.Invoking(() => _handler.HandleAsync(Command("Count", null, label: "  ")))
            .Should().ThrowAsync<ValidationException>();
        _created.Should().BeNull();
    }

    [Fact]
    public async Task Handle_UnknownFunction_ThrowsValidation() =>
        await FluentActions.Invoking(() => _handler.HandleAsync(Command("Median", 6)))
            .Should().ThrowAsync<ValidationException>();

    [Theory]
    [InlineData("Sum", 5)]     // Sum on Text
    [InlineData("Max", 5)]     // Max on Text
    [InlineData("Avg", 7)]     // Avg on Date
    [InlineData("Avg", 10)]    // Avg on a Reference (Record IDs)
    public async Task Handle_FunctionNotValidForField_ThrowsValidation_AndCreatesNothing(string function, int targetFid)
    {
        await FluentActions.Invoking(() => _handler.HandleAsync(Command(function, targetFid)))
            .Should().ThrowAsync<ValidationException>();
        _created.Should().BeNull();
    }

    [Fact]
    public async Task Handle_CombinedTextWithEmptyDelimiter_ThrowsValidation() =>
        await FluentActions.Invoking(() => _handler.HandleAsync(Command("CombinedText", 5, combinedText: new CombinedTextOptions("", null, false, false))))
            .Should().ThrowAsync<ValidationException>();

    [Fact]
    public async Task Handle_EncryptedApp_CreatesTheSummary()
    {
        _appRepo.GetByIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new App { Id = 9, IsEncrypted = true });

        await _handler.HandleAsync(Command("Count", null));

        _created.Should().NotBeNull();
    }

    [Fact]
    public async Task Handle_EncryptedTargetField_CreatesTheSummary()
    {
        TaskFields.Single(f => f.Fid == 6).IsEncrypted = true;   // this test instance's own list

        await _handler.HandleAsync(Command("Sum", 6));

        _created.Should().NotBeNull();
    }

    [Fact]
    public async Task Handle_EncryptedApp_CalculatedTarget_CreatesTheSummary()
    {
        _appRepo.GetByIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new App { Id = 9, IsEncrypted = true });

        await _handler.HandleAsync(Command("Sum", 8));

        _created.Should().NotBeNull();
    }

    // ── What gets saved ──

    [Theory]
    [InlineData("sum", "Sum")]
    [InlineData("DISTINCTCOUNT", "DistinctCount")]
    [InlineData("count", "Count")]
    public async Task Handle_FunctionNameInAnyCasing_IsSavedCanonical(string sent, string saved)
    {
        await _handler.HandleAsync(Command(sent, 6));

        SavedSettings().Function.Should().Be(saved);
    }

    [Fact]
    public async Task Handle_Count_SavesNoTargetEvenIfOneWasSent()
    {
        await _handler.HandleAsync(Command("Count", 6));

        var s = SavedSettings();
        s.Function.Should().Be("Count");
        s.TargetFid.Should().BeNull();
        s.ChildTableId.Should().Be(TaskTableId);
        s.ReferenceFid.Should().Be(10);
        _created!.TypeCode.Should().Be("Summary");
    }

    [Fact]
    public async Task Handle_MaxOfDate_SavesTargetAndItsType()
    {
        await _handler.HandleAsync(Command("Max", 7));

        var s = SavedSettings();
        s.TargetFid.Should().Be(7);
        s.TargetTypeCode.Should().Be("Date");   // drives date rendering of the result
    }

    [Theory]
    [InlineData("DistinctCount", 5)]
    [InlineData("DistinctCount", 7)]
    [InlineData("CombinedText", 6)]
    public async Task Handle_AnyTypeFunctions_AcceptTextDateAndNumberFields(string function, int targetFid)
    {
        await _handler.HandleAsync(Command(function, targetFid));

        SavedSettings().Function.Should().Be(function);
    }

    [Fact]
    public async Task Handle_CombinedText_SavesDelimiterSortAndDistinct()
    {
        await _handler.HandleAsync(Command("CombinedText", 5, combinedText: new CombinedTextOptions("\n", 7, true, true)));

        var s = SavedSettings();
        s.Delimiter.Should().Be("\n");
        s.SortFid.Should().Be(7);
        s.SortDescending.Should().BeTrue();
        s.DistinctValues.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_OtherFunction_DoesNotSaveCombinedTextOptions()
    {
        await _handler.HandleAsync(Command("Sum", 6, combinedText: new CombinedTextOptions(" | ", 7, true, true)));

        var s = SavedSettings();
        s.Delimiter.Should().BeNull();
        s.SortFid.Should().BeNull();
        s.SortDescending.Should().BeFalse();
        s.DistinctValues.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_MatchingCriteria_SavedAsFilterTree_AndOmittedWhenEmpty()
    {
        var criteria = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 6, Operator = "gt", Value = "1000" } }] };

        await _handler.HandleAsync(Command("Count", null, criteria));
        SavedSettings().FilterTree.Should().Contain("\"fieldId\":6").And.Contain("\"operator\":\"gt\"").And.Contain("\"value\":\"1000\"");

        _created = null;
        await _handler.HandleAsync(Command("Count", null, new FilterGroup { Logic = "and", Nodes = [] }));
        SavedSettings().FilterTree.Should().BeNull();
    }

    [Fact]
    public async Task Handle_NestedMatchingCriteria_SavedWithGroupsAndValueModes()
    {
        var criteria = new FilterGroup
        {
            Logic = "and",
            Nodes =
            [
                new FilterNode { Group = new FilterGroup { Logic = "or", Nodes =
                [
                    new FilterNode { Condition = new FilterCondition { FieldId = 5, Operator = "eq", Value = "Open" } },
                    new FilterNode { Condition = new FilterCondition { FieldId = 7, Operator = "during", ValueMode = "duringCurrent", Value = "1:week" } },
                ] } },
            ],
        };

        await _handler.HandleAsync(Command("Count", null, criteria));

        var saved = JsonSerializer.Deserialize<FilterGroup>(SavedSettings().FilterTree!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var group = saved.Nodes.Single().Group!;
        group.Logic.Should().Be("or");
        group.Nodes[1].Condition!.ValueMode.Should().Be("duringCurrent");
    }

    // ── A Reference target: summarized as the key its parent shows ──

    private void ClientsShowClientNameAsTheirKey()
    {
        _relRepo.ListByChildTableAsync(TaskTableId, Arg.Any<CancellationToken>()).Returns(new List<Relationship>
        {
            new() { Id = 1, ParentTableId = ClientTableId, ChildTableId = TaskTableId, ReferenceFid = 10 },
        });
        _tableRepo.GetByIdAsync(ClientTableId, Arg.Any<CancellationToken>())
            .Returns(new AppTable { Id = ClientTableId, PublicId = Guid.NewGuid(), Name = "Client", KeyFieldId = 500 });
        _fieldRepo.ListByTableAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField>
        {
            new() { Id = 500, Fid = 6, AppTableId = ClientTableId, Name = "Client Name", TypeCode = "Text" },
        });
    }

    [Fact]
    public async Task Handle_CombinedTextOfAReferenceWhoseParentShowsATextKey_SavesItAsText()
    {
        ClientsShowClientNameAsTheirKey();

        await _handler.HandleAsync(Command("CombinedText", 10));

        var saved = SavedSettings();
        saved.TargetFid.Should().Be(10);
        saved.TargetTypeCode.Should().Be("Text");
        saved.ResultTypeCode.Should().Be("Text");
    }

    [Theory]
    [InlineData("Max")]
    [InlineData("Min")]
    [InlineData("Sum")]
    public async Task Handle_MaxMinSumOfAReferenceWhoseParentShowsATextKey_SavesItAsTheRecordIdNumber(string function)
    {
        ClientsShowClientNameAsTheirKey();

        await _handler.HandleAsync(Command(function, 10));

        var saved = SavedSettings();
        saved.TargetFid.Should().Be(10);
        saved.TargetTypeCode.Should().Be("Number");
        saved.ResultTypeCode.Should().Be("Number");
    }

    [Fact]
    public async Task Handle_CombinedTextOfAReferenceShowingRecordId_SavesItAsTheReference()
    {
        await _handler.HandleAsync(Command("CombinedText", 10));

        var saved = SavedSettings();
        saved.TargetTypeCode.Should().Be("Reference");
        saved.ResultTypeCode.Should().Be("Text");
    }

    [Fact]
    public async Task Handle_CombinedTextOfANumberFormula_IsSaved()
    {
        await _handler.HandleAsync(Command("CombinedText", 8));

        SavedSettings().Function.Should().Be("CombinedText");
        SavedSettings().ResultTypeCode.Should().Be("Text");
    }

    [Fact]
    public async Task Handle_WhenReferenceIsUnlinked_ThrowsValidation_AndCreatesNothing()
    {
        // The Task table's Client field (fid 10) was converted to Text; it holds "8" and a Client with Id 8 exists.
        TaskFields[4].TypeCode = "Text";

        var act = () => _handler.HandleAsync(Command("Count", null));

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Errors.Values.SelectMany(m => m).Should().Contain(ReferenceLinkState.UnlinkedMessage);
        _created.Should().BeNull();
    }
}
