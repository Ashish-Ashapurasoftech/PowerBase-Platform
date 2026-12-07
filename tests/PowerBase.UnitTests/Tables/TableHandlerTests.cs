using FluentAssertions;
using PowerBase.Application.Relationships.Commands.DeleteRelationship;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Tables.Commands.CreateTable;
using PowerBase.Application.Tables.Commands.DeleteTable;
using PowerBase.Application.Tables.Queries.GetTable;
using PowerBase.Application.Tables.Queries.ListTables;
using PowerBase.Application.Tables.Queries.ListTableNavItems;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Tables;

public class TableHandlerTests
{
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();
    private readonly IAppSeeder _appSeeder = Substitute.For<IAppSeeder>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();

    private static App MakeApp(long id = 10) => new() { Id = id, PublicId = Guid.NewGuid(), Name = "App" };

    private static AppTable MakeTable(long id = 20, long appId = 10) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), AppId = appId, Name = "Contacts"
    };

    public TableHandlerTests()
    {
        _queryContext.TenantId.Returns(1L);
        _queryContext.UserId.Returns(1L);
        _appSeeder.CreateTableWithDefaultsAsync(Arg.Any<AppTable>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var t = ci.Arg<AppTable>();
                t.Id = 20;
                t.PublicId = Guid.NewGuid();
                t.PhysicalTableName = PhysicalNaming.TableName(20L);
                return t;
            });
    }

    // --- CreateTableCommandHandler ---

    [Fact]
    public async Task CreateTable_ValidCommand_CallsSchemaEngineAndReturnsResult()
    {
        var app = MakeApp();
        _appRepo.GetByPublicIdAsync(app.PublicId).Returns(app);
        _tableRepo.NameExistsInAppAsync(app.Id, "Contacts").Returns(false);
        var sut = new CreateTableCommandHandler(_appRepo, _tableRepo, _queryContext, _auditRepo, _appSeeder);

        var result = await sut.HandleAsync(new CreateTableCommand(app.PublicId, "Contacts", null, null, null, null));

        result.Name.Should().Be("Contacts");
        result.PhysicalTableName.Should().Be(PhysicalNaming.TableName(20L));
        await _appSeeder.Received(1).CreateTableWithDefaultsAsync(Arg.Any<AppTable>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateTable_DuplicateName_ThrowsDuplicateException()
    {
        var app = MakeApp();
        _appRepo.GetByPublicIdAsync(app.PublicId).Returns(app);
        _tableRepo.NameExistsInAppAsync(app.Id, "Contacts").Returns(true);
        var sut = new CreateTableCommandHandler(_appRepo, _tableRepo, _queryContext, _auditRepo, _appSeeder);

        await sut.Invoking(s => s.HandleAsync(new CreateTableCommand(app.PublicId, "Contacts", null, null, null, null)))
            .Should().ThrowAsync<DuplicateException>();
    }

    [Fact]
    public async Task CreateTable_EmptyName_ThrowsValidationException()
    {
        var sut = new CreateTableCommandHandler(_appRepo, _tableRepo, _queryContext, _auditRepo, _appSeeder);

        await sut.Invoking(s => s.HandleAsync(new CreateTableCommand(Guid.NewGuid(), "", null, null, null, null)))
            .Should().ThrowAsync<ValidationException>();
    }

    // --- DeleteTableCommandHandler ---

    [Fact]
    public async Task DeleteTable_CallsDeleteOnRepo()
    {
        var id = Guid.NewGuid();
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(id).Returns(table);
        _relRepo.ListByTableAsync(table.Id).Returns(new List<Relationship>());
        
        var deleteRelHandler = new DeleteRelationshipCommandHandler(_tableRepo, _fieldRepo, _relRepo, _recordRepo, _auditRepo);
        var pipelineRepo = Substitute.For<IPipelineRepository>();
        var sut = new DeleteTableCommandHandler(_tableRepo, _fieldRepo, pipelineRepo, _auditRepo, _relRepo, deleteRelHandler);

        await sut.HandleAsync(new DeleteTableCommand(id));

        await _tableRepo.Received(1).DeleteAsync(id, Arg.Any<CancellationToken>());
    }

    // --- GetTableQueryHandler ---

    [Fact]
    public async Task GetTable_ReturnsTableWithFields()
    {
        var table = MakeTable();
        var fields = new List<AppField> { new() { Id = 1, Name = "Name" } };
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id).Returns(fields);
        var sut = new GetTableQueryHandler(_tableRepo, _fieldRepo);

        var result = await sut.HandleAsync(new GetTableQuery(table.PublicId));

        result.Table.Should().BeSameAs(table);
        result.Fields.Should().HaveCount(1);
        result.SummarySourceSettings.Should().BeEmpty();
    }

    [Fact]
    public async Task GetTable_MinMaxSummary_CarriesSourceFieldSettings_OnlyForMinMax()
    {
        var table = MakeTable();
        const string dueDateSettings = "{\"showMonthName\":true}";
        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 30, Name = "Latest Due", TypeCode = "Summary",
                    Settings = "{\"childTableId\":77,\"referenceFid\":10,\"function\":\"Max\",\"targetFid\":6}" },
            new() { Id = 2, Fid = 31, Name = "Tasks", TypeCode = "Summary",
                    Settings = "{\"childTableId\":77,\"referenceFid\":10,\"function\":\"Count\"}" },
            new() { Id = 3, Fid = 32, Name = "Titles", TypeCode = "Summary",
                    Settings = "{\"childTableId\":77,\"referenceFid\":10,\"function\":\"CombinedText\",\"targetFid\":5}" },
            new() { Id = 4, Fid = 33, Name = "Earliest Due", TypeCode = "Summary",
                    Settings = "{\"childTableId\":77,\"referenceFid\":10,\"function\":\"Min\",\"targetFid\":6}" },
        };
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id).Returns(fields);
        _fieldRepo.ListByTableAsync(77).Returns(new List<AppField>
        {
            new() { Id = 50, Fid = 5, Name = "Title", TypeCode = "Text", Settings = "{}" },
            new() { Id = 60, Fid = 6, Name = "Due Date", TypeCode = "Date", Settings = dueDateSettings },
        });
        var sut = new GetTableQueryHandler(_tableRepo, _fieldRepo);

        var result = await sut.HandleAsync(new GetTableQuery(table.PublicId));

        result.SummarySourceSettings.Should().BeEquivalentTo(new Dictionary<long, string?> { [1] = dueDateSettings, [4] = dueDateSettings });
        await _fieldRepo.Received(1).ListByTableAsync(77, Arg.Any<CancellationToken>());   // once per child table
    }

    [Fact]
    public async Task GetTable_LookupsAndSumAvgSummaries_CarryTheirSourceFieldSettings()
    {
        var table = MakeTable();
        const string amountSettings = "{\"decimals\":0,\"symbol\":\"₹\"}";
        const string budgetSettings = "{\"decimals\":2,\"separator\":\",\"}";
        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 30, Name = "Total Amount", TypeCode = "Summary",
                    Settings = "{\"childTableId\":77,\"referenceFid\":10,\"function\":\"Sum\",\"targetFid\":6}" },
            new() { Id = 2, Fid = 31, Name = "Average Amount", TypeCode = "Summary",
                    Settings = "{\"childTableId\":77,\"referenceFid\":10,\"function\":\"Avg\",\"targetFid\":6}" },
            new() { Id = 3, Fid = 32, Name = "Budget", TypeCode = "Lookup",
                    Settings = "{\"sourceTableId\":88,\"sourceFid\":9,\"sourceTypeCode\":\"Currency\"}" },
            new() { Id = 4, Fid = 33, Name = "City", TypeCode = "Lookup",
                    Settings = "{\"sourceTableId\":88,\"sourceFid\":12,\"sourceTypeCode\":\"Address\",\"sourceSubField\":\"city\"}" },
        };
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id).Returns(fields);
        _fieldRepo.ListByTableAsync(77).Returns(new List<AppField> { new() { Id = 60, Fid = 6, Name = "Amount", TypeCode = "Currency", Settings = amountSettings } });
        _fieldRepo.ListByTableAsync(88).Returns(new List<AppField>
        {
            new() { Id = 90, Fid = 9, Name = "Budget", TypeCode = "Currency", Settings = budgetSettings },
            new() { Id = 120, Fid = 12, Name = "Address", TypeCode = "Address", Settings = "{\"displayBold\":true}" },
        });
        var sut = new GetTableQueryHandler(_tableRepo, _fieldRepo);

        var result = await sut.HandleAsync(new GetTableQuery(table.PublicId));

        // An address part is plain text — the Address field's settings don't describe it.
        result.SummarySourceSettings.Should().BeEquivalentTo(new Dictionary<long, string?> { [1] = amountSettings, [2] = amountSettings, [3] = budgetSettings });
    }

    [Fact]
    public async Task GetTable_LookupOfALookup_LaysTheMiddleLookupsOwnDisplayOverItsSource()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id).Returns(new List<AppField>
        {
            new() { Id = 1, Fid = 30, Name = "Client Budget", TypeCode = "Lookup", Settings = "{\"sourceTableId\":88,\"sourceFid\":9}" },
        });
        _fieldRepo.ListByTableAsync(88).Returns(new List<AppField>
        {
            new() { Id = 90, Fid = 9, Name = "Budget", TypeCode = "Lookup",
                    Settings = "{\"sourceTableId\":99,\"sourceFid\":4,\"display\":{\"decimals\":0,\"displayBold\":null}}" },
        });
        _fieldRepo.ListByTableAsync(99).Returns(new List<AppField>
        {
            new() { Id = 40, Fid = 4, Name = "Budget", TypeCode = "Currency", Settings = "{\"decimals\":2,\"symbol\":\"$\"}" },
        });
        var sut = new GetTableQueryHandler(_tableRepo, _fieldRepo);

        var result = await sut.HandleAsync(new GetTableQuery(table.PublicId));

        using var shown = System.Text.Json.JsonDocument.Parse(result.SummarySourceSettings[1]!);
        shown.RootElement.GetProperty("decimals").GetInt32().Should().Be(0);   // the middle lookup's own
        shown.RootElement.GetProperty("symbol").GetString().Should().Be("$");  // the source's
        shown.RootElement.TryGetProperty("displayBold", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetTable_References_CarryTheKeyTheyShow_AsTheRecordReadResolvesIt()
    {
        var table = MakeTable();
        // Department (88) has a Set Key (Name, Text); Project (99) none; Client (77) has a Set Key but the
        // relationship's Display Key (Since, Date) overrides it.
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id).Returns(new List<AppField>
        {
            new() { Id = 1, Fid = 10, Name = "Department", TypeCode = "Reference", Settings = "{\"relationshipId\":5,\"parentTableId\":88}" },
            new() { Id = 2, Fid = 11, Name = "Project", TypeCode = "Reference", Settings = "{\"relationshipId\":6,\"parentTableId\":99}" },
            new() { Id = 3, Fid = 12, Name = "Client", TypeCode = "Reference", Settings = "{\"relationshipId\":7,\"parentTableId\":77}" },
            new() { Id = 4, Fid = 13, Name = "Notes", TypeCode = "Text" },
        });
        _relRepo.ListByChildTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(new List<Relationship>
        {
            new() { Id = 5, ParentTableId = 88, ChildTableId = table.Id, ReferenceFid = 10 },
            new() { Id = 6, ParentTableId = 99, ChildTableId = table.Id, ReferenceFid = 11 },
            new() { Id = 7, ParentTableId = 77, ChildTableId = table.Id, ReferenceFid = 12, DisplayKeyFieldId = 771 },
        });
        _tableRepo.GetByIdAsync(88, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 88, KeyFieldId = 881 });
        _tableRepo.GetByIdAsync(99, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 99 });
        _tableRepo.GetByIdAsync(77, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 77, KeyFieldId = 772 });
        _fieldRepo.ListByTableAsync(88).Returns(new List<AppField> { new() { Id = 881, Fid = 6, Name = "Name", TypeCode = "Text" } });
        _fieldRepo.ListByTableAsync(99).Returns(new List<AppField>());
        _fieldRepo.ListByTableAsync(77).Returns(new List<AppField>
        {
            new() { Id = 771, Fid = 8, Name = "Since", TypeCode = "Date" },
            new() { Id = 772, Fid = 9, Name = "Code", TypeCode = "Text" },
        });
        var sut = new GetTableQueryHandler(_tableRepo, _fieldRepo, _relRepo);

        var result = await sut.HandleAsync(new GetTableQuery(table.PublicId));

        result.ReferenceKeys.Should().BeEquivalentTo(new Dictionary<long, ReferenceKey>
        {
            [1] = new(6, "Text"),       // the parent's Set Key
            [2] = new(3, "Number"),     // Record ID#
            [3] = new(8, "Date"),       // the relationship's Display Key, over the parent's Set Key
        });
    }

    [Fact]
    public async Task GetTable_NoReferences_ReadsNoRelationships()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id).Returns(new List<AppField> { new() { Id = 1, Fid = 6, Name = "Name", TypeCode = "Text" } });
        var sut = new GetTableQueryHandler(_tableRepo, _fieldRepo, _relRepo);

        var result = await sut.HandleAsync(new GetTableQuery(table.PublicId));

        result.ReferenceKeys.Should().BeEmpty();
        await _relRepo.DidNotReceiveWithAnyArgs().ListByChildTableAsync(default, default);
    }

    [Fact]
    public async Task GetTable_NoMinMaxSummaries_ReadsNoChildTables()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id).Returns(new List<AppField>
        {
            new() { Id = 2, Fid = 31, Name = "Tasks", TypeCode = "Summary", Settings = "{\"childTableId\":77,\"referenceFid\":10,\"function\":\"Count\"}" },
        });
        var sut = new GetTableQueryHandler(_tableRepo, _fieldRepo);

        await sut.HandleAsync(new GetTableQuery(table.PublicId));

        await _fieldRepo.DidNotReceive().ListByTableAsync(77, Arg.Any<CancellationToken>());
    }

    // --- ListTablesQueryHandler ---

    private static PowerBase.Application.Common.Models.AppTableListRow Row(long id, string name, string? singular = null, bool inBar = true, int createdDay = 1) =>
        new() { Id = id, PublicId = Guid.NewGuid(), Name = name, SingularLabel = singular, IsShowInBar = inBar, CreatedOn = new DateTime(2026, 1, createdDay, 0, 0, 0, DateTimeKind.Utc) };

    private ListTablesQueryHandler ListTablesSut(App app, IReadOnlyList<PowerBase.Application.Common.Models.AppTableListRow> rows,
        Dictionary<long, int>? records = null, Dictionary<long, int>? fields = null)
    {
        _appRepo.GetByPublicIdAsync(app.PublicId).Returns(app);
        _tableRepo.ListRowsByAppAsync(app.Id, Arg.Any<CancellationToken>()).Returns(rows);
        _tableRepo.GetRecordCountsByAppAsync(app.Id, Arg.Any<CancellationToken>()).Returns((IReadOnlyDictionary<long, int>)(records ?? new Dictionary<long, int>()));
        _fieldRepo.CountVisibleByTableAsync(app.Id, Arg.Any<CancellationToken>()).Returns((IReadOnlyDictionary<long, int>)(fields ?? new Dictionary<long, int>()));
        return new ListTablesQueryHandler(_appRepo, _tableRepo, _fieldRepo);
    }

    [Fact]
    public async Task ListTables_DoesNotChangeTheSharedCachedRows()
    {
        var app = MakeApp();
        var row = Row(1, "Contacts");
        var sut = ListTablesSut(app, new[] { row }, records: new() { [1] = 5 });

        var result = await sut.HandleAsync(new ListTablesQuery(app.PublicId));
        result.Items[0].Name = "Changed by a caller";

        row.Name.Should().Be("Contacts");
    }

    [Fact]
    public async Task ListTables_Search_MatchesNameOrSingularLabel_IgnoringCase()
    {
        var app = MakeApp();
        var sut = ListTablesSut(app, new[] { Row(1, "Clients"), Row(2, "Sessions", singular: "Client Session"), Row(3, "Notes") });

        var result = await sut.HandleAsync(new ListTablesQuery(app.PublicId, Search: "  CLIENT "));

        result.Total.Should().Be(2);
        result.Items.Select(i => i.Name).Should().Equal("Clients", "Sessions");
    }

    [Fact]
    public async Task ListTables_IsShowInBarFilter_KeepsOnlyMatchingTables()
    {
        var app = MakeApp();
        var sut = ListTablesSut(app, new[] { Row(1, "Shown", inBar: true), Row(2, "Hidden", inBar: false) });

        var shown = await sut.HandleAsync(new ListTablesQuery(app.PublicId, IsShowInBar: true));
        var hidden = await sut.HandleAsync(new ListTablesQuery(app.PublicId, IsShowInBar: false));
        var all = await sut.HandleAsync(new ListTablesQuery(app.PublicId));

        shown.Items.Select(i => i.Name).Should().Equal("Shown");
        hidden.Items.Select(i => i.Name).Should().Equal("Hidden");
        all.Total.Should().Be(2);
    }

    [Fact]
    public async Task ListTables_SortsByRecordCountAndFieldCount_BothDirections_TiesByInternalId()
    {
        var app = MakeApp();
        var sut = ListTablesSut(app, new[] { Row(1, "A"), Row(2, "B"), Row(3, "C") },
            records: new() { [1] = 10, [2] = 30, [3] = 10 }, fields: new() { [1] = 1, [2] = 2, [3] = 3 });

        var byRecordsDesc = await sut.HandleAsync(new ListTablesQuery(app.PublicId, SortBy: "recordCount", SortDesc: true));
        var byRecordsAsc = await sut.HandleAsync(new ListTablesQuery(app.PublicId, SortBy: "recordCount"));
        var byFieldsDesc = await sut.HandleAsync(new ListTablesQuery(app.PublicId, SortBy: "fieldCount", SortDesc: true));

        byRecordsDesc.Items.Select(i => i.Name).Should().Equal("B", "A", "C");
        byRecordsAsc.Items.Select(i => i.Name).Should().Equal("A", "C", "B");
        byFieldsDesc.Items.Select(i => i.Name).Should().Equal("C", "B", "A");
    }

    [Fact]
    public async Task ListTables_SortsByCreatedOnAndSingularLabel_UnknownSortFallsBackToName()
    {
        var app = MakeApp();
        var sut = ListTablesSut(app, new[]
        {
            Row(1, "Zed", singular: "b", createdDay: 3), Row(2, "Amy", singular: null, createdDay: 1), Row(3, "Bob", singular: "a", createdDay: 2),
        });

        var byCreated = await sut.HandleAsync(new ListTablesQuery(app.PublicId, SortBy: "createdOn"));
        var bySingular = await sut.HandleAsync(new ListTablesQuery(app.PublicId, SortBy: "singularLabel"));
        var unknown = await sut.HandleAsync(new ListTablesQuery(app.PublicId, SortBy: "'; DROP TABLE x"));

        byCreated.Items.Select(i => i.Name).Should().Equal("Amy", "Bob", "Zed");
        bySingular.Items.Select(i => i.Name).Should().Equal("Amy", "Bob", "Zed"); // null label first, like SQL ascending
        unknown.Items.Select(i => i.Name).Should().Equal("Amy", "Bob", "Zed");
    }

    [Fact]
    public async Task ListTables_Paging_ReturnsTheRequestedSlice_AndTheTotalOfAllMatches()
    {
        var app = MakeApp();
        var sut = ListTablesSut(app, Enumerable.Range(1, 25).Select(i => Row(i, $"T{i:00}")).ToList());

        var second = await sut.HandleAsync(new ListTablesQuery(app.PublicId, Page: 2, PageSize: 10));
        var last = await sut.HandleAsync(new ListTablesQuery(app.PublicId, Page: 3, PageSize: 10));
        var beyond = await sut.HandleAsync(new ListTablesQuery(app.PublicId, Page: 9, PageSize: 10));
        var huge = await sut.HandleAsync(new ListTablesQuery(app.PublicId, Page: int.MaxValue, PageSize: int.MaxValue));

        second.Total.Should().Be(25);
        second.Items.Select(i => i.Name).Should().Equal(Enumerable.Range(11, 10).Select(i => $"T{i:00}"));
        last.Items.Should().HaveCount(5);
        beyond.Items.Should().BeEmpty();
        beyond.Total.Should().Be(25);
        huge.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task ListTables_ReturnsTablesForApp_WithCountsFromTheirOwnReads()
    {
        var app = MakeApp();
        var contacts = Row(1, "Contacts");
        var companies = Row(2, "Companies");
        var sut = ListTablesSut(app, new[] { contacts, companies },
            records: new() { [1] = 40, [2] = 7 }, fields: new() { [1] = 12 });

        var result = await sut.HandleAsync(new ListTablesQuery(app.PublicId));

        result.Total.Should().Be(2);
        result.Items.Select(i => i.Name).Should().Equal("Companies", "Contacts"); // default order: name ascending
        var shownContacts = result.Items.Single(i => i.PublicId == contacts.PublicId);
        shownContacts.RecordCount.Should().Be(40);
        shownContacts.FieldCount.Should().Be(12);
        var shownCompanies = result.Items.Single(i => i.PublicId == companies.PublicId);
        shownCompanies.RecordCount.Should().Be(7);
        shownCompanies.FieldCount.Should().Be(0); // a table with no visible field has no entry
    }

    // --- ListTableNavItemsQueryHandler ---

    [Fact]
    public async Task ListTableNavItems_ReturnsEveryTableForApp_Unpaginated()
    {
        var app = MakeApp();
        var items = new List<PowerBase.Application.Common.Models.AppTableNavItemDto>
        {
            new() { PublicId = Guid.NewGuid(), Name = "Contacts", IsShowInBar = true },
            new() { PublicId = Guid.NewGuid(), Name = "Companies", IsShowInBar = false },
        };
        _appRepo.GetByPublicIdAsync(app.PublicId).Returns(app);
        _tableRepo.ListNavByAppAsync(app.Id, Arg.Any<CancellationToken>()).Returns(items);
        var sut = new ListTableNavItemsQueryHandler(_appRepo, _tableRepo);

        var result = await sut.HandleAsync(new ListTableNavItemsQuery(app.PublicId));

        result.Should().HaveCount(2);
        result.Should().Contain(t => t.Name == "Contacts" && t.IsShowInBar);
        result.Should().Contain(t => t.Name == "Companies" && !t.IsShowInBar);
    }
}
