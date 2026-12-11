using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Records.Queries.GetRecord;

public class GetRecordQueryHandler
{
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IUserRepository _userRepo;
    private readonly IFormulaProjector _formulaProjector;
    private readonly IRelationalProjector _relationalProjector;
    private readonly PowerBase.Formula.FormulaEngine? _formulaEngine;
    private readonly Microsoft.Extensions.Logging.ILogger _logger;

    public GetRecordQueryHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRolePermissionEnforcer enforcer,
        IUserRepository userRepo,
        IFormulaProjector formulaProjector,
        IRelationalProjector relationalProjector,
        PowerBase.Formula.FormulaEngine? formulaEngine = null,
        Microsoft.Extensions.Logging.ILogger<GetRecordQueryHandler>? logger = null)
    {
        _formulaEngine = formulaEngine;
        _logger = (Microsoft.Extensions.Logging.ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _enforcer = enforcer;
        _userRepo = userRepo;
        _formulaProjector = formulaProjector;
        _relationalProjector = relationalProjector;
    }

    /// <summary>
    /// Maps the numeric Record ID# used in record URLs (/rid/{n}) to the record's PublicId. Only
    /// resolves the id — the caller must then go through <see cref="HandleAsync"/>, which applies
    /// every view-scope / filter check, so a number the user cannot see behaves like one that does
    /// not exist.
    /// </summary>
    public async Task<Guid> ResolveRecordNumberAsync(Guid tablePublicId, long recordNumber, CancellationToken ct = default)
    {
        var table = await _tableRepo.GetByPublicIdAsync(tablePublicId, ct);
        var publicId = await _recordRepo.FindPublicIdByRecordIdAsync(table, recordNumber, ct);
        return publicId ?? throw new NotFoundException("Record", recordNumber.ToString());
    }

    public async Task<Records.RecordResult> HandleAsync(GetRecordQuery query, CancellationToken ct = default)
    {
        var table = await _tableRepo.GetByPublicIdAsync(query.TablePublicId, ct);
        var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);

        var access = await _enforcer.GetTableAccessAsync(table, fields, ct);

        // Level 1: ViewScope = None → this user cannot see any records in this table.
        if (!access.CanView)
            throw new NotFoundException("Record", query.RecordPublicId);

        // ViewFilter conditions on Formula/Lookup/Summary fields have no physical column, so the
        // SQL EXISTS check below silently drops them (same as CountAsync/ListAsync). Split them
        // out and evaluate in-memory against the projected record — mirroring how
        // RunReportQueryHandler applies formula-field conditions — so a role ViewFilter based on
        // a computed field is actually enforced on direct record-ID access, not bypassed.
        var formulaFids = fields
            .Where(f => f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();
        var (physicalViewFilter, formulaViewFilter) = FormulaFilterSorter.SplitFilterTree(access.ViewFilter, formulaFids);

        // Level 2 & 3: Enforce OwnRecords (ViewScope) AND the physical part of the role ViewFilter.
        // Both are evaluated together in a single SQL EXISTS query so a restricted record
        // is indistinguishable from a non-existent one — the security principle that a
        // record the user cannot see does not exist for them.
        if (!access.Unrestricted && (physicalViewFilter != null || access.RestrictToCreatedBy != null))
        {
            var isVisible = await _recordRepo.ExistsWithViewFilterAsync(
                table,
                fields,
                query.RecordPublicId,
                viewFilter: physicalViewFilter,
                restrictToCreatedBy: access.RestrictToCreatedBy,
                ct);

            if (!isVisible)
                throw new NotFoundException("Record", query.RecordPublicId);
        }

        // A field whose column is missing (a ghost field) is left out of this read instead of failing it (see GhostFieldGuard).
        var (row, visibleFields) = await PowerBase.Application.Records.GhostFieldGuard.ReadAsync(
            access.VisibleFields,
            readFields => _recordRepo.GetByPublicIdAsync(table, readFields, query.RecordPublicId, ct: ct),
            _logger, table.Id);
        // A single record fetched here backs the Add/Edit Record form's own picker for User/
        // MultiUser fields — that picker is keyed by userPublicId Guid (see
        // AppUserPickerResponse), not a display name, so this needs the Guid resolution
        // (ResolveUserPublicIdsAsync), unlike every other read path (list/table, Summary/Chart,
        // export) which wants a ready-to-display name instead. userNames is still resolved too —
        // RecordResult.FromRow keeps using it for the read-only CreatedBy/ModifiedBy system
        // columns regardless of userPublicIds.
        // A caller that names the fields it needs (Quickbase API reads: clist / select) gets only those computed fields — and
        // the computed fields they depend on — projected. Projecting every Summary of a table on each record read hung
        // API_DoQuery on a 1.14M-row table (2026-12-08). Without OnlyFids every visible field is projected, as before.
        var projectFields = query.OnlyFids is { } only
            ? ComputedFieldClosure.FieldsToProject(visibleFields, only.Concat(FilterFids(formulaViewFilter)), _formulaEngine)
            : visibleFields;
        var relational = await _relationalProjector.ProjectAsync(table, projectFields, [row], ct);
        var computed = _formulaProjector.Project(projectFields, [row], relational, table);
        var userNames = await RunReportQueryHandler.ResolveUserNamesAsync([row], visibleFields, _userRepo, ct, computed);
        var userPublicIds = await RunReportQueryHandler.ResolveUserPublicIdsAsync([row], visibleFields, _userRepo, ct);

        // Level 4: Enforce the formula/lookup part of the ViewFilter now that computed values exist.
        if (!access.Unrestricted && formulaViewFilter != null)
        {
            var matches = FormulaFilterSorter.ApplyFormulaFilters([(row, computed[0])], formulaViewFilter, fields);
            if (matches.Count == 0)
                throw new NotFoundException("Record", query.RecordPublicId);
        }

        return Records.RecordResult.FromRow(row, visibleFields, userNames, computed[0], userPublicIds, fields);
    }

    private static IEnumerable<long> FilterFids(PowerBase.Application.Reports.FilterGroup? tree)
    {
        if (tree is null) yield break;
        foreach (var node in tree.Nodes)
        {
            if (node.Condition is { } c)
            {
                yield return c.FieldId;
                if (c.ValueFieldId is long other) yield return other;
            }
            foreach (var fid in FilterFids(node.Group)) yield return fid;
        }
    }
}
