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

/// <summary>A Summary counts / aggregates only the child records the user may view (Settings → summary of all Clients: "Number of
/// clients"), and is blank when it reads a hidden child field.</summary>
public class PermissionAwareSummaryTests
{
    private const long SettingsTableId = 1, ClientsTableId = 2;
    private const int RegionFid = 7, AgeFid = 8, RefFid = 100, SummaryFid = 101;

    private readonly IRelationalProjector _inner = Substitute.For<IRelationalProjector>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly AppTable _settings = new() { Id = SettingsTableId, AppId = 1 };
    private readonly AppTable _clients = new() { Id = ClientsTableId, AppId = 1 };
    private readonly List<AppField> _clientFields =
    [
        new() { Id = RegionFid, Fid = RegionFid, AppTableId = ClientsTableId, Name = "Region", TypeCode = "Text" },
        new() { Id = AgeFid, Fid = AgeFid, AppTableId = ClientsTableId, Name = "Age", TypeCode = "Number" },
    ];

    public PermissionAwareSummaryTests()
    {
        _tableRepo.GetByIdAsync(ClientsTableId, Arg.Any<CancellationToken>()).Returns(_clients);
        _fieldRepo.ListByTableAsync(ClientsTableId, Arg.Any<CancellationToken>()).Returns(_clientFields);
        // First answer: every client counted (15439). A re-run with narrowed criteria is answered with 7720.
        _inner.ProjectAsync(_settings, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var narrowed = ((IReadOnlyList<AppField>)call[1]).Any(f => (f.Settings ?? "").Contains(RegionFid.ToString()) && (f.Settings ?? "").Contains("East"));
                return ((IReadOnlyList<IReadOnlyDictionary<string, object?>>)call[2])
                    .Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?> { [SummaryFid] = narrowed ? 7720 : 15439 }).ToList();
            });
    }

    private AppField Summary(string function = "Count", int? target = null) => new()
    {
        Id = SummaryFid, Fid = SummaryFid, AppTableId = SettingsTableId, Name = "Number of clients", TypeCode = "Summary",
        Settings = JsonSerializer.Serialize(new SummarySettings { ChildTableId = ClientsTableId, ReferenceFid = RefFid, Function = function, TargetFid = target }),
    };

    private async Task<IReadOnlyList<IReadOnlyDictionary<long, object?>>> Run(AppField summary) =>
        await new PermissionAwareRelationalProjector(_inner, _enforcer, _tableRepo, _fieldRepo, Substitute.For<IRecordRepository>(),
                Substitute.For<IRelationshipRepository>(), Substitute.For<IFormulaProjector>(), _queryContext)
            .ProjectAsync(_settings, [summary], [new Dictionary<string, object?> { ["Id"] = 1L }]);

    private void ClientsAccess(string scope = RecordScopes.AllRecords, FilterGroup? viewFilter = null, params int[] hidden) =>
        _enforcer.GetTableAccessAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext
        {
            Unrestricted = false, ViewScope = scope, ViewFilter = viewFilter,
            VisibleFields = _clientFields.Where(f => !hidden.Contains(f.Fid!.Value)).ToList(),
        });

    private static FilterGroup East() =>
        new() { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = RegionFid, Operator = "eq", Value = "East" } }] };

    [Fact]
    public async Task Summary_counts_only_the_clients_the_user_may_view()
    {
        ClientsAccess(viewFilter: East());
        (await Run(Summary()))[0][SummaryFid].Should().Be(7720);
    }

    [Fact]
    public async Task Summary_is_not_recomputed_when_the_user_sees_every_client()
    {
        ClientsAccess();
        (await Run(Summary()))[0][SummaryFid].Should().Be(15439);
    }

    [Fact]
    public async Task Summary_of_a_table_the_user_cannot_view_is_empty()
    {
        ClientsAccess(scope: RecordScopes.None);
        (await Run(Summary()))[0][SummaryFid].Should().Be(0);
        (await Run(Summary("Sum", AgeFid)))[0][SummaryFid].Should().BeNull();
    }

    [Fact]
    public async Task Summary_reading_a_hidden_field_is_blank()
    {
        ClientsAccess(hidden: AgeFid);
        (await Run(Summary("Sum", AgeFid)))[0][SummaryFid].Should().BeNull();
    }

    [Fact]
    public async Task Own_records_scope_adds_created_by_the_current_user()
    {
        _enforcer.GetTableAccessAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(new TableAccessContext
        {
            Unrestricted = false, ViewScope = RecordScopes.OwnRecords, VisibleFields = _clientFields, RestrictToCreatedBy = 5L,
        });
        await Run(Summary());
        await _inner.Received().ProjectAsync(_settings,
            Arg.Is<IReadOnlyList<AppField>>(l => l.Any(f => f.Settings!.Contains("isCurrentUser"))),
            Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>());
    }
}
