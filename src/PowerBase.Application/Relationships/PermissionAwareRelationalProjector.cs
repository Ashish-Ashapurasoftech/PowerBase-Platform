using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.Relationships;

/// <summary>
/// The relational projector as the current USER sees it. <see cref="RelationalProjector"/> reads other tables' rows and
/// knows nothing about permissions; this wrapper takes away what the user may not see in the answer:
/// <list type="bullet">
/// <item>a Lookup pulls nothing from a parent record the user cannot view (Data Permissions: Custom Rules / own records),
/// nor from a parent field hidden for them (Field access = None) — it is blank;</item>
/// <item>a Reference shows no display key for a parent record the user cannot view or whose key field is hidden (the
/// stored Record ID# of the row's own column stays — it belongs to this record);</item>
/// <item>a Summary counts and aggregates only the child records the user may view, and is blank when it reads a child field
/// hidden for them (two users can see different totals).</item>
/// </list>
/// The rule is the same one a direct read of the parent table applies, so a record the user cannot see does not exist for
/// them in any shape — including as a value pulled into another table. Super Admins and PowerFlow runs (which have their
/// own access guard) get the unfiltered answer.
/// Kept as a wrapper, not a change inside <see cref="RelationalProjector"/>, so that file stays as it is.
/// </summary>
public sealed class PermissionAwareRelationalProjector : IRelationalProjector
{
    private readonly IRelationalProjector _inner;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRelationshipRepository _relRepo;
    private readonly IFormulaProjector _formulaProjector;
    private readonly IQueryContext _queryContext;

    /// <summary>A parent table's access for this request (one lookup per table, however many rows or fields read it).</summary>
    private readonly Dictionary<long, ParentAccess> _parents = new();

    public PermissionAwareRelationalProjector(
        IRelationalProjector inner, IRolePermissionEnforcer enforcer, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo, IRelationshipRepository relRepo, IFormulaProjector formulaProjector, IQueryContext queryContext)
    {
        _inner = inner;
        _enforcer = enforcer;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _relRepo = relRepo;
        _formulaProjector = formulaProjector;
        _queryContext = queryContext;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<long, object?>>> ProjectAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        CancellationToken ct = default)
    {
        var maps = await _inner.ProjectAsync(table, fields, rows, ct);
        if (rows.Count == 0 || _queryContext.IsSuperAdmin || _queryContext.IsPipelineExecution) return maps;

        var lookups = fields
            .Where(f => f.TypeCode == "Lookup" && f.Fid.HasValue)
            .Select(f => (Field: f, Settings: FormulaTypeMap.ParseLookupSettings(f.Settings)))
            .Where(x => x.Settings is { SourceTableId: not null, ReferenceFid: not null, SourceFid: not null })
            .ToList();
        var refs = fields
            .Where(f => f.TypeCode == "Reference" && f.Fid.HasValue)
            .Select(f => (Field: f, Settings: FormulaTypeMap.ParseReferenceSettings(f.Settings)))
            .Where(x => x.Settings is { ParentTableId: not null })
            .ToList();
        var summaries = fields
            .Where(f => f.TypeCode == "Summary" && f.Fid.HasValue)
            .Select(f => (Field: f, Settings: FormulaTypeMap.ParseSummarySettings(f.Settings)))
            .Where(x => x.Settings is { ChildTableId: not null, ReferenceFid: not null })
            .ToList();
        if (lookups.Count == 0 && refs.Count == 0 && summaries.Count == 0) return maps;

        // Work on copies: the inner maps may be shared (an empty map for rows with nothing to project).
        var result = new Dictionary<long, object?>[maps.Count];
        for (var i = 0; i < maps.Count; i++) result[i] = new Dictionary<long, object?>(maps[i]);

        await TrimSummariesAsync(table, summaries, rows, result, ct);
        if (lookups.Count == 0 && refs.Count == 0) return result;

        Dictionary<long, Relationship>? relsById = null;
        Dictionary<int, Relationship>? relsByRefFid = null;

        var parentTableIds = lookups.Select(l => l.Settings!.SourceTableId!.Value)
            .Concat(refs.Select(r => r.Settings!.ParentTableId!.Value))
            .Distinct().ToList();

        foreach (var parentTableId in parentTableIds)
        {
            var parent = await GetParentAsync(parentTableId, ct);
            if (parent.Access.Unrestricted) continue;

            var tableLookups = lookups.Where(l => l.Settings!.SourceTableId!.Value == parentTableId).ToList();
            var tableRefs = refs.Where(r => r.Settings!.ParentTableId!.Value == parentTableId).ToList();

            // The parent row each of this table's rows points to, per reference column.
            var refFids = tableLookups.Select(l => l.Settings!.ReferenceFid!.Value)
                .Concat(tableRefs.Select(r => r.Field.Fid!.Value))
                .Distinct().ToList();
            var parentIdOf = new long?[rows.Count, refFids.Count];
            var allIds = new HashSet<long>();
            for (var i = 0; i < rows.Count; i++)
                for (var c = 0; c < refFids.Count; c++)
                    if (TryGetLong(rows[i], PhysicalNaming.ColumnName(refFids[c]), out var id)) { parentIdOf[i, c] = id; allIds.Add(id); }
            if (allIds.Count == 0) continue;

            var viewable = await ViewableIdsAsync(parent, allIds, ct);

            foreach (var (field, settings) in tableLookups)
            {
                var c = refFids.IndexOf(settings!.ReferenceFid!.Value);
                var sourceVisible = parent.VisibleFids.Contains(settings.SourceFid!.Value);
                for (var i = 0; i < rows.Count; i++)
                    if (parentIdOf[i, c] is long pid && (!sourceVisible || !viewable.Contains(pid)))
                        result[i][field.Fid!.Value] = null;
            }

            if (tableRefs.Count == 0) continue;
            if (relsById is null)
            {
                var childRels = await _relRepo.ListByChildTableAsync(table.Id, ct);
                relsById = childRels.ToDictionary(r => r.Id);
                relsByRefFid = childRels.GroupBy(r => r.ReferenceFid).ToDictionary(g => g.Key, g => g.First());
            }
            foreach (var (field, settings) in tableRefs)
            {
                var c = refFids.IndexOf(field.Fid!.Value);
                var rel = settings!.RelationshipId is long relId && relsById.TryGetValue(relId, out var r)
                    ? r : relsByRefFid!.GetValueOrDefault(field.Fid!.Value);
                var key = KeyFieldResolver.ResolveDisplayKey(rel, parent.Table, parent.Fields);
                var keyVisible = key is null || !key.Fid.HasValue || parent.VisibleFids.Contains(key.Fid.Value);
                for (var i = 0; i < rows.Count; i++)
                    if (parentIdOf[i, c] is long pid && (!keyVisible || !viewable.Contains(pid)))
                        result[i].Remove(field.Fid!.Value); // back to the row's own stored Record ID#
            }
        }

        return result;
    }

    // ── Summaries: only the child records the user may view ─────────────────────────────────────────────────

    private static readonly JsonSerializerOptions FilterJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Fid of the system field "Record Owner" (the column CreatedBy).</summary>
    private const long RecordOwnerFid = 4;

    private async Task TrimSummariesAsync(
        AppTable table, List<(AppField Field, SummarySettings? Settings)> summaries,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, Dictionary<long, object?>[] result, CancellationToken ct)
    {
        var recompute = new List<AppField>();
        foreach (var (field, settings) in summaries)
        {
            var child = await GetParentAsync(settings!.ChildTableId!.Value, ct); // any other table: its access for this user
            if (child.Access.Unrestricted) continue;
            var fid = field.Fid!.Value;
            var function = SummaryFunctions.Normalize(settings.Function);

            // No view access at all, or a field the summary reads is hidden: nothing to show.
            if (!child.Access.CanView || ReadsHiddenField(settings, child))
            {
                var blank = function is SummaryFunctions.Count or SummaryFunctions.DistinctCount ? (object?)0
                    : function == SummaryFunctions.Exists ? false : null;
                foreach (var map in result) map[fid] = blank;
                continue;
            }
            if (child.Access.ViewFilter is null && child.Access.RestrictToCreatedBy is null) continue;

            // Same read, narrowed to what the user may view: the child's view rules (and, for own records, "created by the
            // current user") are added to the summary's own matching criteria.
            var merged = new FilterGroup { Logic = "and" };
            if (ParseFilter(settings.FilterTree) is { } own) merged.Nodes.Add(new FilterNode { Group = own });
            if (child.Access.ViewFilter is { } view) merged.Nodes.Add(new FilterNode { Group = view });
            if (child.Access.RestrictToCreatedBy is not null)
                merged.Nodes.Add(new FilterNode { Condition = new FilterCondition { FieldId = RecordOwnerFid, Operator = "isCurrentUser" } });

            var clone = field.Clone();
            clone.Settings = WithFilterTree(field.Settings, JsonSerializer.Serialize(merged));
            recompute.Add(clone);
        }
        if (recompute.Count == 0) return;

        var narrowed = await _inner.ProjectAsync(table, recompute, rows, ct);
        for (var i = 0; i < result.Length && i < narrowed.Count; i++)
            foreach (var f in recompute)
                result[i][f.Fid!.Value] = narrowed[i].TryGetValue(f.Fid!.Value, out var v) ? v : null;
    }

    /// <summary>The summary reads a child field the user cannot see: the field it aggregates, the one it orders by, or one its
    /// matching criteria compare.</summary>
    private static bool ReadsHiddenField(SummarySettings s, ParentAccess child)
    {
        if (s.TargetFid is int target && !child.VisibleFids.Contains(target)) return true;
        if (s.SortFid is int sort && !child.VisibleFids.Contains(sort)) return true;
        var read = new HashSet<long>();
        CollectChildFids(ParseFilter(s.FilterTree), read);
        return read.Any(fid => !child.VisibleFids.Contains(fid));
    }

    /// <summary>Child fields a criteria tree reads. A "parentField" comparison's other side is on the PARENT table: not counted.</summary>
    private static void CollectChildFids(FilterGroup? group, HashSet<long> fids)
    {
        if (group?.Nodes is null) return;
        foreach (var node in group.Nodes)
        {
            if (node.Condition is { } c)
            {
                fids.Add(c.FieldId);
                if (c.ValueFieldId.HasValue && !string.Equals(c.ValueMode, "parentField", StringComparison.OrdinalIgnoreCase))
                    fids.Add(c.ValueFieldId.Value);
            }
            CollectChildFids(node.Group, fids);
        }
    }

    private static FilterGroup? ParseFilter(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<FilterGroup>(json, FilterJson); }
        catch (JsonException) { return null; }
    }

    /// <summary>The summary's settings JSON with its matching-criteria text replaced — nothing else in it changes.</summary>
    private static string WithFilterTree(string? settingsJson, string filterTreeJson)
    {
        var node = (string.IsNullOrWhiteSpace(settingsJson) ? null : JsonNode.Parse(settingsJson)) as JsonObject ?? new JsonObject();
        var key = node.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, "filterTree", StringComparison.OrdinalIgnoreCase)) ?? "filterTree";
        node[key] = filterTreeJson;
        return node.ToJsonString();
    }

    // ── what the user may see of a parent table ─────────────────────────────────────────────────────────────

    private sealed class ParentAccess
    {
        public required AppTable Table { get; init; }
        public required IReadOnlyList<AppField> Fields { get; init; }
        public required TableAccessContext Access { get; init; }
        public required IReadOnlySet<long> VisibleFids { get; init; }
        /// <summary>Parent row Id → may the user view it (decided once per row for this request).</summary>
        public Dictionary<long, bool> Decided { get; } = new();
    }

    private async Task<ParentAccess> GetParentAsync(long tableId, CancellationToken ct)
    {
        if (_parents.TryGetValue(tableId, out var cached)) return cached;
        var table = await _tableRepo.GetByIdAsync(tableId, ct);
        var fields = await _fieldRepo.ListByTableAsync(tableId, ct);
        var access = await _enforcer.GetTableAccessAsync(table, fields, ct);
        var visible = access.Unrestricted
            ? new HashSet<long>()
            : access.VisibleFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value).ToHashSet();
        return _parents[tableId] = new ParentAccess { Table = table, Fields = fields, Access = access, VisibleFids = visible };
    }

    /// <summary>Which of the parent rows the user may view: View access of the table (none / own records / Custom Rules), judged on
    /// just these rows. A rule on a physical field is evaluated on the row's own values; one on a Formula / Lookup / Summary on
    /// the values the record read would show (those are projected first, unfiltered — a rule is judged on the real data).</summary>
    private async Task<IReadOnlySet<long>> ViewableIdsAsync(ParentAccess parent, IReadOnlySet<long> ids, CancellationToken ct)
    {
        var access = parent.Access;
        if (!access.CanView) return new HashSet<long>();
        if (access.ViewFilter is null && access.RestrictToCreatedBy is null) return ids;

        var toDecide = ids.Where(id => !parent.Decided.ContainsKey(id)).ToList();
        if (toDecide.Count > 0)
        {
            var referenced = new HashSet<long>();
            CollectFids(access.ViewFilter, referenced);
            var computedFids = parent.Fields
                .Where(f => f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings))
                .Select(f => (long)f.Fid!.Value).ToHashSet();
            var needsComputed = referenced.Overlaps(computedFids);
            var readFields = needsComputed
                ? parent.Fields
                : parent.Fields.Where(f => f.IsSystem || (f.Fid.HasValue && referenced.Contains(f.Fid.Value))).ToList();

            var byId = await _recordRepo.GetRowsByIdsAsync(parent.Table, readFields, toDecide, ct);
            var rowIds = new List<long>();
            var rows = new List<IReadOnlyDictionary<string, object?>>();
            foreach (var (id, raw) in byId)
            {
                var row = new Dictionary<string, object?>(raw);
                if (!row.ContainsKey("Id")) row["Id"] = id;
                if (access.RestrictToCreatedBy is long owner
                    && !(row.TryGetValue("CreatedBy", out var cb) && cb is not null && SafeToLong(cb) == owner))
                {
                    parent.Decided[id] = false;
                    continue;
                }
                rowIds.Add(id);
                rows.Add(row);
            }

            HashSet<long> matching;
            if (access.ViewFilter is null)
                matching = rowIds.ToHashSet();
            else
            {
                IReadOnlyList<IReadOnlyDictionary<long, object?>>? computed = null;
                if (needsComputed && rows.Count > 0)
                {
                    var relational = await _inner.ProjectAsync(parent.Table, readFields, rows, ct);
                    computed = _formulaProjector.Project(readFields, rows, relational, parent.Table);
                }
                matching = EncryptedRowFilter.MatchingIds(rows, readFields, access.ViewFilter, computed).ToHashSet();
            }
            foreach (var id in rowIds) parent.Decided[id] = matching.Contains(id);
            // A row that no longer exists (or was not returned) is not viewable either.
            foreach (var id in toDecide) parent.Decided.TryAdd(id, false);
        }

        return ids.Where(id => parent.Decided.GetValueOrDefault(id)).ToHashSet();
    }

    private static void CollectFids(FilterGroup? group, HashSet<long> fids)
    {
        if (group?.Nodes is null) return;
        foreach (var node in group.Nodes)
        {
            if (node.Condition is { } c)
            {
                fids.Add(c.FieldId);
                if (c.ValueFieldId.HasValue) fids.Add(c.ValueFieldId.Value);
            }
            CollectFids(node.Group, fids);
        }
    }

    private static bool TryGetLong(IReadOnlyDictionary<string, object?> row, string key, out long value)
    {
        value = 0;
        if (!row.TryGetValue(key, out var v) || v is null) return false;
        try { value = Convert.ToInt64(v, CultureInfo.InvariantCulture); return true; }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException) { return false; }
    }

    private static long? SafeToLong(object v)
    {
        try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException) { return null; }
    }
}
