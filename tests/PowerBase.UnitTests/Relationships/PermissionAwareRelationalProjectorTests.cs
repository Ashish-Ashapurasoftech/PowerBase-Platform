using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using Xunit;

namespace PowerBase.UnitTests.Relationships;

/// <summary>A value pulled in from another table (Lookup) is blank when the user cannot view that parent record, or the parent's
/// field is hidden for them. The parent here is "Clients", the viewer may see only the East region.</summary>
public class PermissionAwareRelationalProjectorTests
{
    private const long ClientsTableId = 1, SessionsTableId = 2;
    private const int RegionFid = 7, NameFid = 8, RefFid = 100, LookupFid = 101;

    private readonly IRelationalProjector _inner = Substitute.For<IRelationalProjector>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();

    private readonly AppTable _clients = new() { Id = ClientsTableId, AppId = 1 };
    private readonly AppTable _sessions = new() { Id = SessionsTableId, AppId = 1 };
    private readonly List<AppField> _clientFields =
    [
        new() { Id = RegionFid, Fid = RegionFid, AppTableId = ClientsTableId, Name = "Region", TypeCode = "Text" },
        new() { Id = NameFid, Fid = NameFid, AppTableId = ClientsTableId, Name = "Name", TypeCode = "Text" },
    ];
    private readonly AppField _lookup;

    public PermissionAwareRelationalProjectorTests()
    {
        _lookup = new AppField
        {
            Id = LookupFid, Fid = LookupFid, AppTableId = SessionsTableId, Name = "Client name", TypeCode = "Lookup",
            Settings = JsonSerializer.Serialize(new LookupSettings { ReferenceFid = RefFid, SourceTableId = ClientsTableId, SourceFid = NameFid }),
        };
        _tableRepo.GetByIdAsync(ClientsTableId, Arg.Any<CancellationToken>()).Returns(_clients);
        _fieldRepo.ListByTableAsync(ClientsTableId, Arg.Any<CancellationToken>()).Returns(_clientFields);
        _recordRepo.GetRowsByIdsAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>>
            {
                [1] = new Dictionary<string, object?> { [PhysicalNaming.ColumnName(RegionFid)] = "East", [PhysicalNaming.ColumnName(NameFid)] = "Alice" },
                [2] = new Dictionary<string, object?> { [PhysicalNaming.ColumnName(RegionFid)] = "West", [PhysicalNaming.ColumnName(NameFid)] = "Bob" },
            });
        // What the unfiltered projector returns: the looked-up name of every row.
        _inner.ProjectAsync(_sessions, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(call => ((IReadOnlyList<IReadOnlyDictionary<string, object?>>)call[2]).Select(r =>
                (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>
                { [LookupFid] = Convert.ToInt64(r[PhysicalNaming.ColumnName(RefFid)]) == 1 ? "Alice" : "Bob" }).ToList());
    }

    private PermissionAwareRelationalProjector Sut() => new(_inner, _enforcer, _tableRepo, _fieldRepo, _recordRepo,
        Substitute.For<IRelationshipRepository>(), Substitute.For<IFormulaProjector>(), _queryContext);

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> SessionRows() =>
    [
        new Dictionary<string, object?> { ["Id"] = 10L, [PhysicalNaming.ColumnName(RefFid)] = 1L },
        new Dictionary<string, object?> { ["Id"] = 11L, [PhysicalNaming.ColumnName(RefFid)] = 2L },
    ];

    private async Task<IReadOnlyList<IReadOnlyDictionary<long, object?>>> Run() =>
        await Sut().ProjectAsync(_sessions, [_lookup], SessionRows());

    private void ViewerSeesRegion(string region, params int[] visibleFids) =>
        _enforcer.GetTableAccessAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext
        {
            Unrestricted = false,
            ViewScope = RecordScopes.AllRecords,
            VisibleFields = _clientFields.Where(f => visibleFids.Contains(f.Fid!.Value)).ToList(),
            ViewFilter = new FilterGroup { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = RegionFid, Operator = "eq", Value = region } }] },
        });

    [Fact]
    public async Task Lookup_of_a_record_the_user_cannot_view_is_blank()
    {
        ViewerSeesRegion("East", RegionFid, NameFid);
        var maps = await Run();
        maps[0][LookupFid].Should().Be("Alice");   // viewable client
        maps[1][LookupFid].Should().BeNull();       // West client: not viewable
    }

    [Fact]
    public async Task Lookup_of_a_hidden_field_is_blank_even_for_viewable_records()
    {
        ViewerSeesRegion("East", RegionFid); // Name is hidden
        var maps = await Run();
        maps[0][LookupFid].Should().BeNull();
        maps[1][LookupFid].Should().BeNull();
    }

    [Fact]
    public async Task No_view_access_to_the_table_blanks_every_lookup()
    {
        _enforcer.GetTableAccessAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = false, ViewScope = RecordScopes.None, VisibleFields = _clientFields });
        var maps = await Run();
        maps.Should().OnlyContain(m => m[LookupFid] == null);
    }

    [Fact]
    public async Task Unrestricted_access_changes_nothing()
    {
        _enforcer.GetTableAccessAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = true });
        var maps = await Run();
        maps[0][LookupFid].Should().Be("Alice");
        maps[1][LookupFid].Should().Be("Bob");
    }

    [Fact]
    public async Task Super_admin_and_powerflow_runs_get_the_unfiltered_answer()
    {
        ViewerSeesRegion("East", RegionFid, NameFid);
        _queryContext.IsSuperAdmin.Returns(true);
        (await Run())[1][LookupFid].Should().Be("Bob");

        _queryContext.IsSuperAdmin.Returns(false);
        _queryContext.IsPipelineExecution.Returns(true);
        (await Run())[1][LookupFid].Should().Be("Bob");
    }

    [Fact]
    public async Task Own_records_scope_only_shows_records_the_user_created()
    {
        _queryContext.UserId.Returns(5L);
        _recordRepo.GetRowsByIdsAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>>
            {
                [1] = new Dictionary<string, object?> { ["CreatedBy"] = 5L, [PhysicalNaming.ColumnName(NameFid)] = "Alice" },
                [2] = new Dictionary<string, object?> { ["CreatedBy"] = 9L, [PhysicalNaming.ColumnName(NameFid)] = "Bob" },
            });
        _enforcer.GetTableAccessAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext
        {
            Unrestricted = false, ViewScope = RecordScopes.OwnRecords, VisibleFields = _clientFields, RestrictToCreatedBy = 5L,
        });
        var maps = await Run();
        maps[0][LookupFid].Should().Be("Alice");
        maps[1][LookupFid].Should().BeNull();
    }
}
