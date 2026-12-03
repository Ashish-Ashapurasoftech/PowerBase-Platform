using FluentAssertions;
using NSubstitute;
using PowerBase.Application.AuditLogs;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Records;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using Xunit;

namespace PowerBase.UnitTests.AuditLogs;

/// <summary>Who may read the activity log: one record's history needs the permission and a record the user may view; an app's audit needs
/// View Audit Logs and never shows the history of records the user may not see.</summary>
public class AuditLogAccessTests
{
    private static readonly Guid AppGuid = Guid.NewGuid(), TableGuid = Guid.NewGuid(), RecordGuid = Guid.NewGuid();
    private const long AppId = 10, FullTableId = 100, RestrictedTableId = 101;

    private readonly IQueryContext _ctx = Substitute.For<IQueryContext>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRolePermissionEnforcer _enforcer = Substitute.For<IRolePermissionEnforcer>();
    private readonly IAppAccessService _appAccess = Substitute.For<IAppAccessService>();
    private readonly IRecordVisibility _visibility = Substitute.For<IRecordVisibility>();

    private readonly AppTable _full = new() { Id = FullTableId, PublicId = TableGuid, AppId = AppId };
    private readonly AppTable _restricted = new() { Id = RestrictedTableId, PublicId = Guid.NewGuid(), AppId = AppId };

    public AuditLogAccessTests()
    {
        _ctx.UserId.Returns(7L);
        _appRepo.GetByPublicIdAsync(AppGuid, Arg.Any<CancellationToken>()).Returns(new App { Id = AppId, PublicId = AppGuid });
        _tableRepo.GetByPublicIdAsync(TableGuid, Arg.Any<CancellationToken>()).Returns(_full);
        _tableRepo.GetByIdAsync(FullTableId, Arg.Any<CancellationToken>()).Returns(_full);
        _tableRepo.ListByAppAsync(AppId, Arg.Any<CancellationToken>()).Returns(new List<AppTable> { _full, _restricted });
        _fieldRepo.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        _enforcer.GetTableAccessAsync(_full, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = true });
        _enforcer.GetTableAccessAsync(_restricted, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = false, ViewScope = RecordScopes.AllRecords, ViewFilter = new PowerBase.Application.Reports.FilterGroup() });
    }

    private AuditLogAccess Sut() => new(_ctx, _auditRepo, _appRepo, _tableRepo, _fieldRepo, _enforcer, _appAccess, _visibility);

    private void Has(params string[] codes)
    {
        _appAccess.RequirePermissionByAppIdAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            codes.Contains((string)call[1]) ? Task.CompletedTask : throw new UnauthorizedActionException("no"));
    }

    [Fact]
    public async Task Admins_read_everything()
    {
        _ctx.IsTenantAdmin.Returns(true);
        (await Sut().ResolveAsync(null, null, null, null, null)).Should().Be(AuditScope.Everything);
        _ctx.IsTenantAdmin.Returns(false);
        _ctx.IsSuperAdmin.Returns(true);
        (await Sut().ResolveAsync(null, null, null, null, null)).Should().Be(AuditScope.Everything);
    }

    [Fact]
    public async Task Not_signed_in_or_no_scope_is_refused()
    {
        Has(PermissionCodes.AuditLogsRead);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Sut().ResolveAsync(null, null, null, null, null));   // names nothing
        _ctx.UserId.Returns(0L);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Sut().ResolveAsync(AppGuid, null, null, null, null));
    }

    [Fact]
    public async Task App_audit_needs_view_audit_logs()
    {
        Has(PermissionCodes.RecordsRead);
        await Assert.ThrowsAsync<UnauthorizedActionException>(() => Sut().ResolveAsync(AppGuid, null, null, null, null));
    }

    [Fact]
    public async Task App_audit_leaves_out_record_history_of_tables_the_user_does_not_fully_see()
    {
        Has(PermissionCodes.AuditLogsRead);
        var scope = await Sut().ResolveAsync(AppGuid, null, null, null, null);
        scope.Empty.Should().BeFalse();
        scope.ExcludeRecordTableIds.Should().Equal(RestrictedTableId);
        scope.ExcludeUnattributedRecords.Should().BeTrue();
    }

    [Fact]
    public async Task App_audit_with_full_view_everywhere_has_no_exclusions()
    {
        Has(PermissionCodes.AuditLogsRead);
        _enforcer.GetTableAccessAsync(_restricted, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = true });
        (await Sut().ResolveAsync(AppGuid, null, null, null, null)).Should().Be(AuditScope.Everything);
    }

    [Fact]
    public async Task One_record_stream_needs_the_permission()
    {
        Has(PermissionCodes.RecordsRead);
        _auditRepo.FindRecordLogScopeAsync(RecordGuid.ToString(), Arg.Any<CancellationToken>()).Returns((AppId, FullTableId));
        await Assert.ThrowsAsync<UnauthorizedActionException>(() =>
            Sut().ResolveAsync(null, null, "Record", RecordGuid.ToString(), null));
    }

    [Fact]
    public async Task One_record_stream_is_empty_for_a_record_the_user_may_not_see()
    {
        Has(PermissionCodes.AuditLogsReadOfStream);
        _auditRepo.FindRecordLogScopeAsync(RecordGuid.ToString(), Arg.Any<CancellationToken>()).Returns((AppId, FullTableId));
        _visibility.IsViewableAsync(_full, RecordGuid, Arg.Any<CancellationToken>()).Returns(false);
        (await Sut().ResolveAsync(null, null, "Record", RecordGuid.ToString(), null)).Should().Be(AuditScope.Nothing);
    }

    [Fact]
    public async Task One_record_stream_is_allowed_for_a_viewable_record()
    {
        Has(PermissionCodes.AuditLogsReadOfStream);
        _auditRepo.FindRecordLogScopeAsync(RecordGuid.ToString(), Arg.Any<CancellationToken>()).Returns((AppId, FullTableId));
        _visibility.IsViewableAsync(_full, RecordGuid, Arg.Any<CancellationToken>()).Returns(true);
        (await Sut().ResolveAsync(null, null, "Record", RecordGuid.ToString(), null)).Should().Be(AuditScope.Everything);
    }

    [Fact]
    public async Task Record_by_table_and_number_must_be_viewable()
    {
        Has(PermissionCodes.AuditLogsRead);
        _visibility.ResolveViewableAsync(_full, 5, Arg.Any<CancellationToken>()).Returns((Guid?)null);
        (await Sut().ResolveAsync(null, TableGuid, null, null, 5)).Should().Be(AuditScope.Nothing);

        _visibility.ResolveViewableAsync(_full, 5, Arg.Any<CancellationToken>()).Returns(RecordGuid);
        (await Sut().ResolveAsync(null, TableGuid, null, null, 5)).Should().Be(AuditScope.Everything);
    }

    [Fact]
    public async Task Unknown_record_has_no_history()
    {
        Has(PermissionCodes.AuditLogsRead);
        _auditRepo.FindRecordLogScopeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(((long?, long?)?)null);
        (await Sut().ResolveAsync(null, null, "Record", RecordGuid.ToString(), null)).Should().Be(AuditScope.Nothing);
    }
}
