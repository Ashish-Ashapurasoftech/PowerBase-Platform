using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// Every Table report answer may be shared through the report result cache (Redis, ≤ 60 s), like Summary / Chart answers — product
/// decision: no encryption guard for Table reports. The cache's own key (tenant, user, every permission/metadata version, the tenant
/// database's rowversion counter, the whole question) decides who may be served what.
/// </summary>
public class ReportTableResultCacheTests
{
    private const long AppId = 7;

    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IReportRepository _reportRepo = Substitute.For<IReportRepository>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly PowerBase.Application.Relationships.IRelationalProjector _relationalProjector = Substitute.For<PowerBase.Application.Relationships.IRelationalProjector>();

    private readonly AppTable _table = new() { Id = 5, AppId = AppId, PublicId = Guid.NewGuid(), Name = "T", PhysicalTableName = PhysicalNaming.TableName(5) };
    private readonly Report _report;

    public ReportTableResultCacheTests()
    {
        _queryContext.TenantId.Returns(1L);
        _queryContext.UserId.Returns(1L);
        _report = new Report
        {
            Id = 10, PublicId = Guid.NewGuid(), AppTableId = _table.Id, Name = "R", ReportType = "Table", Visibility = "Personal",
            Definition = JsonSerializer.Serialize(new ReportDefinition { Columns = [1L] }), CreatedOn = DateTime.UtcNow,
        };
        _relationalProjector.ProjectAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => (IReadOnlyList<IReadOnlyDictionary<long, object?>>)ci.Arg<IReadOnlyList<IReadOnlyDictionary<string, object?>>>()
                .Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());
    }

    private async Task<PagedReportRunResult> RunAsync(bool appEncrypted, bool fieldEncrypted = false)
    {
        var field = new AppField { Id = 1, Fid = 1, Name = "Name", TypeCode = "Text", IsReportable = true, IsEncrypted = fieldEncrypted };
        var row = new Dictionary<string, object?> { ["PublicId"] = Guid.NewGuid(), ["CreatedOn"] = DateTime.UtcNow, [PhysicalNaming.ColumnName(1)] = "Alice" };
        _reportRepo.GetVisibleReportAsync(Arg.Any<Guid>()).Returns(_report);
        _tableRepo.GetByIdAsync(_table.Id).Returns(_table);
        _appRepo.GetByIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(new App { IsEncrypted = appEncrypted });
        _fieldRepo.ListByTableAsync(_table.Id).Returns(new List<AppField> { field });
        _recordRepo.ListAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), 1, 20,
            Arg.Any<FilterGroup?>(), Arg.Any<IReadOnlyList<SortSpec>?>())
            .Returns(new List<IReadOnlyDictionary<string, object?>> { row });
        _recordRepo.CountAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(1);
        _enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(new TableAccessContext
            {
                Unrestricted = true,
                VisibleFields = ci.Arg<IReadOnlyList<AppField>>(),
                EditableFieldIds = ci.Arg<IReadOnlyList<AppField>>().Where(f => !f.IsSystem).Select(f => f.Id).ToHashSet(),
            }));
        var sut = new RunReportQueryHandler(_reportRepo, _tableRepo, _fieldRepo, _recordRepo, _enforcer, Substitute.For<IUserRepository>(),
            Substitute.For<PowerBase.Application.Formulas.IFormulaProjector>(), _relationalProjector, Substitute.For<IAzureSearchService>(),
            Substitute.For<IAppUserRepository>(), _queryContext, Substitute.For<ILogger<RunReportQueryHandler>>(), appRepo: _appRepo);
        return await sut.HandleAsync(new RunReportQuery(_report.PublicId, 1, 20));
    }

    [Fact]
    public async Task Table_report_of_an_unencrypted_app_may_be_cached()
    {
        var result = await RunAsync(appEncrypted: false);

        result.TotalCount.Should().Be(1);
        result.MayCacheResult.Should().BeTrue();
    }

    [Fact]
    public async Task Table_report_of_an_encrypted_app_may_be_cached()
    {
        var result = await RunAsync(appEncrypted: true);

        result.MayCacheResult.Should().BeTrue();
    }

    [Fact]
    public async Task Table_report_with_an_encrypted_field_may_be_cached()
    {
        var result = await RunAsync(appEncrypted: false, fieldEncrypted: true);

        result.MayCacheResult.Should().BeTrue();
    }

    [Fact]
    public async Task Table_report_does_not_read_the_whole_app_field_list_to_decide()
    {
        await RunAsync(appEncrypted: false);

        await _fieldRepo.DidNotReceive().ListByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }
}
