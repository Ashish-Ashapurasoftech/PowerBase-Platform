using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using System.Linq;

namespace PowerBase.Application.Records.Queries.GetDistinctFieldValues;

public record DistinctValuesResponse(IReadOnlyList<string> Values, bool ExceedsLimit);

public record GetDistinctFieldValuesQuery(Guid TableId, int FieldFid, int Limit = 25, string? SubField = null);

public class GetDistinctFieldValuesQueryHandler
{
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IUserRepository _userRepo;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IRelationalProjector _relationalProjector;
    private readonly IFormulaProjector _formulaProjector;
    private readonly PowerBase.Application.Compute.IMaterializedFieldState? _materialized;
    private readonly Records.IQueryPlanGuard? _queryGuard;
    private readonly IAppRepository? _appRepo;

    public GetDistinctFieldValuesQueryHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IUserRepository userRepo,
        IRolePermissionEnforcer enforcer,
        IRelationalProjector relationalProjector,
        IFormulaProjector formulaProjector,
        PowerBase.Application.Compute.IMaterializedFieldState? materialized = null,
        Records.IQueryPlanGuard? queryGuard = null,
        IAppRepository? appRepo = null)
    {
        _appRepo = appRepo;
        _queryGuard = queryGuard;
        _materialized = materialized;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _userRepo = userRepo;
        _enforcer = enforcer;
        _relationalProjector = relationalProjector;
        _formulaProjector = formulaProjector;
    }

    public async Task<DistinctValuesResponse> HandleAsync(GetDistinctFieldValuesQuery query, CancellationToken ct = default)
    {
        var table = await _tableRepo.GetByPublicIdAsync(query.TableId, ct);
        if (table == null) return new DistinctValuesResponse(new List<string>(), false);

        var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        var field = fields.FirstOrDefault(f => f.Fid == query.FieldFid);
        if (field == null) return new DistinctValuesResponse(new List<string>(), false);
        var fieldForValues = field;
        await KeepOutOfAnswerCacheWhenSensitiveAsync(table, field, ct);

        // Calculated fields have no f_ column. A Ready stored one (c_{fid}) lists its stored values — the ones the report filter compares;
        // any other returns empty (the frontend falls back to text input).
        if (FormulaTypeMap.IsComputedField(field.TypeCode, field.Settings))
        {
            var ready = _materialized is null ? new HashSet<long>() : await _materialized.ReadyFieldIdsAsync(ct);
            if (!ready.Contains(field.Id) || Compute.MaterializedReadFields.StandIn(field) is not { } standIn)
                return new DistinctValuesResponse(new List<string>(), true);
            fieldForValues = standIn;
        }

        // Only values of records the role may view, and only for a field it may see — otherwise the dropdown
        // would reveal values from records hidden by its Custom Rules / Own records scope.
        var access = await _enforcer.GetTableAccessAsync(table, fields, ct);
        if (!access.CanView || !access.VisibleFields.Any(f => f.Id == field.Id))
            return new DistinctValuesResponse(new List<string>(), false);
        // The View rule goes into the distinct query itself when it can run in SQL (every row of any table); only a rule on a
        // calculated field without a stored column becomes an id list, which is complete or refused (never the first rows only).
        var scope = await Records.ViewableRowIds.ResolveScopeAsync(
            access, table, fields, _recordRepo, _relationalProjector, _formulaProjector, ct,
            _materialized is null ? null : await _materialized.ReadyFieldIdsAsync(ct), _queryGuard);
        if (scope.Kind == Records.ViewRowScopeKind.None) return new DistinctValuesResponse(new List<string>(), false);

        var (values, exceedsLimit) = scope.Kind == Records.ViewRowScopeKind.Sql
            ? await _recordRepo.GetDistinctFieldValuesAsync(
                table, fieldForValues, query.Limit, query.SubField, ct,
                scopeFilter: scope.Filter, scopeFields: scope.Fields, scopeRestrictToCreatedBy: scope.RestrictToCreatedBy)
            : await _recordRepo.GetDistinctFieldValuesAsync(
                table, fieldForValues, query.Limit, query.SubField, ct, scope.Ids);

        // User/MultiUser (incl. the built-in Record Owner/Last Modified By system fields) store
        // a plain core.[User].Id (BIGINT) in the tenant column — RecordRepository intentionally
        // returns those raw, since the user directory itself lives in the CONTROL database it
        // has no connection to. Resolve names here via IUserRepository (the same one
        // RunReportQueryHandler.ResolveUserNamesAsync uses for the main record grid), and
        // re-pack each option as "{id}|{name}" — same composite-pair convention the Phone branch
        // inside GetDistinctFieldValuesAsync already uses, so the frontend's existing split logic
        // (table-report-view.component.ts's splitDistinctOption) picks it up unchanged.
        if ((field.TypeCode == "User" || field.TypeCode == "MultiUser") && values.Count > 0)
        {
            var ids = values
                .Select(v => long.TryParse(v, out var id) ? id : (long?)null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToList();
            var names = await _userRepo.GetNamesByIdsAsync(ids, ct);
            values = values
                .Select(v => long.TryParse(v, out var id) && names.TryGetValue(id, out var name) ? $"{v}|{name}" : v)
                .ToList();
        }

        return new DistinctValuesResponse(values, exceedsLimit);
    }

    /// <summary>
    /// The list may be kept in the shared answer cache (<see cref="IDataAnswerCache"/>, Redis) — but not when it shows decrypted values: an
    /// encrypted field's values never rest in plain text outside the database. The open read scope (null when no cache is learning from
    /// this call) is marked incomplete, which keeps the answer out. A user's name is looked up in the user directory, which no table
    /// version sees, so those lists only get the short lifetime.
    /// </summary>
    private async Task KeepOutOfAnswerCacheWhenSensitiveAsync(AppTable table, AppField field, CancellationToken ct)
    {
        if (ReportReadScope.Current is not { } read) return;
        // Without the app there is no telling whether the whole app is encrypted: assume it is.
        var appEncrypted = _appRepo is null || (await _appRepo.GetByIdAsync(table.AppId, ct)).IsEncrypted;
        if (EncryptedRowFilter.IsEncrypted(field, appEncrypted)) read.MarkIncomplete();
        if (field.TypeCode is "User" or "MultiUser") read.MarkShortLived();
    }
}
