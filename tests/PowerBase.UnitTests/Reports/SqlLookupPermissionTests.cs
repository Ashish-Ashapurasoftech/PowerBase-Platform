using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using Xunit;

namespace PowerBase.UnitTests.Reports;

/// <summary>A report filters or sorts a Lookup in SQL (the parent column, read through the row's reference) only when the user sees every record
/// of the parent and the pulled field — otherwise a filter on "Client Region" would show which clients exist and what a hidden field holds.</summary>
public class SqlLookupPermissionTests
{
    private const long ChildTableId = 2, ParentTableId = 1;
    private const int ReferenceFid = 10, LookupFid = 11, SourceFid = 7;

    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly AppTable _parent = new() { Id = ParentTableId, AppId = 1 };
    private readonly AppTable _child = new() { Id = ChildTableId, AppId = 1 };
    private readonly AppField _source = new() { Id = 70, Fid = SourceFid, AppTableId = ParentTableId, Name = "Region", TypeCode = "Text" };
    private readonly List<AppField> _childFields;

    public SqlLookupPermissionTests()
    {
        _childFields =
        [
            new AppField { Id = 100, Fid = ReferenceFid, AppTableId = ChildTableId, Name = "Client", TypeCode = "Reference" },
            new AppField
            {
                Id = 101, Fid = LookupFid, AppTableId = ChildTableId, Name = "Client Region", TypeCode = "Lookup",
                Settings = JsonSerializer.Serialize(new LookupSettings
                {
                    ReferenceFid = ReferenceFid, SourceTableId = ParentTableId, SourceFid = SourceFid, SourceTypeCode = "Text",
                }),
            },
        ];
        _tableRepo.GetByIdAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(_parent);
        _fieldRepo.ListByTableAsync(ParentTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { _source });
        _appRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new App { Id = 1, IsEncrypted = false });
    }

    private async Task<IReadOnlySet<long>?> Run()
    {
        var sut = new RunReportQueryHandler(Substitute.For<IReportRepository>(), _tableRepo, _fieldRepo, Substitute.For<IRecordRepository>(), _enforcer,
            Substitute.For<IUserRepository>(), Substitute.For<PowerBase.Application.Formulas.IFormulaProjector>(),
            Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>(), Substitute.For<IAzureSearchService>(), Substitute.For<IAppUserRepository>(),
            Substitute.For<IQueryContext>(), Substitute.For<ILogger<RunReportQueryHandler>>(), _appRepo);
        var method = typeof(RunReportQueryHandler).GetMethod("SqlReadableLookupFidsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task<IReadOnlySet<long>?>)method.Invoke(sut, [_child, _childFields, false, new long[] { LookupFid }, CancellationToken.None])!;
        return await task;
    }

    private void Parent(TableAccessContext access) =>
        _enforcer.GetTableAccessAsync(_parent, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>()).Returns(access);

    [Fact]
    public async Task Whole_parent_and_field_visible_keeps_the_sql_shortcut()
    {
        Parent(new TableAccessContext { Unrestricted = true });
        (await Run()).Should().Contain(LookupFid);

        Parent(new TableAccessContext { Unrestricted = false, ViewScope = RecordScopes.AllRecords, VisibleFields = [_source] });
        (await Run()).Should().Contain(LookupFid);
    }

    [Fact]
    public async Task Restricted_parent_records_use_the_permission_aware_values_instead()
    {
        Parent(new TableAccessContext
        {
            Unrestricted = false, ViewScope = RecordScopes.AllRecords, VisibleFields = [_source],
            ViewFilter = new FilterGroup { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = SourceFid, Operator = "eq", Value = "East" } }] },
        });
        (await Run()).Should().BeNull();
    }

    [Fact]
    public async Task Own_records_scope_or_no_view_or_hidden_field_also_opt_out()
    {
        Parent(new TableAccessContext { Unrestricted = false, ViewScope = RecordScopes.OwnRecords, RestrictToCreatedBy = 5, VisibleFields = [_source] });
        (await Run()).Should().BeNull();

        Parent(new TableAccessContext { Unrestricted = false, ViewScope = RecordScopes.None, VisibleFields = [_source] });
        (await Run()).Should().BeNull();

        Parent(new TableAccessContext { Unrestricted = false, ViewScope = RecordScopes.AllRecords, VisibleFields = [] }); // Region hidden
        (await Run()).Should().BeNull();
    }
}
