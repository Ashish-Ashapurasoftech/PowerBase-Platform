using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Records;

/// <summary>
/// The row Ids of a table the current user may view under the role's View rules (Custom Rules and Own records),
/// for endpoints that read values across many records without returning the records themselves — filter
/// dropdowns (distinct values) and reference pickers (parent options). Conditions on physical fields run in SQL;
/// conditions on Formula/Lookup/Summary fields have no column, so they are evaluated in memory, as in GetRecord.
/// </summary>
public static class ViewableRowIds
{
    /// <summary>Null when the user may view every row (no restriction to apply).</summary>
    public static async Task<IReadOnlyCollection<long>?> ResolveAsync(
        TableAccessContext access, AppTable table, IReadOnlyList<AppField> fields,
        IRecordRepository recordRepo, IRelationalProjector relationalProjector, IFormulaProjector formulaProjector,
        CancellationToken ct = default)
    {
        if (access.Unrestricted) return null;
        if (!access.CanView) return [];
        if (access.ViewFilter is null && access.RestrictToCreatedBy is null) return null;

        var formulaFids = fields
            .Where(f => f.Fid.HasValue && FormulaTypeMap.IsComputedField(f.TypeCode, f.Settings))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();
        var (physical, formula) = FormulaFilterSorter.SplitFilterTree(access.ViewFilter, formulaFids);

        // Fast path: if the filter contains only physical fields (or no filter), query only the row Ids directly — every one of them, with no
        // row cap (a table with more records than any cap would otherwise lose the viewable ones beyond it).
        if (formula is null)
        {
            return await recordRepo.ListMatchingRowIdsAsync(
                table, fields, physical, restrictToCreatedBy: access.RestrictToCreatedBy, maxRows: int.MaxValue, timeoutSeconds: 120, ct: ct);
        }

        // Formula conditions require in-memory evaluation: select only fields needed by formula/physical filter.
        var neededFids = new HashSet<long>();
        CollectReferencedFids(access.ViewFilter, neededFids);
        var minimalFields = fields.Where(f => f.Fid.HasValue && (neededFids.Contains(f.Fid.Value) || f.IsSystem)).ToList();
        if (minimalFields.Count == 0) minimalFields = fields.ToList();

        // The table is read in keyset batches (Id after the last one), each projected and judged on its own, so there is no cap on how many
        // records are covered and memory holds one batch plus the Ids that passed — not the whole table.
        var viewable = new List<long>();
        long afterId = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await recordRepo.ListBatchAfterIdAsync(
                table, minimalFields, afterId, BatchSize, physical, access.RestrictToCreatedBy, ct);
            if (rows.Count == 0) break;
            afterId = Convert.ToInt64(rows[^1]["Id"], System.Globalization.CultureInfo.InvariantCulture);

            var relational = await relationalProjector.ProjectAsync(table, minimalFields, rows, ct);
            var computed = formulaProjector.Project(minimalFields, rows, relational, table);
            foreach (var pair in FormulaFilterSorter.ApplyFormulaFilters(rows.Zip(computed, (r, c) => (r, c)), formula, minimalFields))
                if (pair.Row.TryGetValue("Id", out var id) && id is not null)
                    viewable.Add(Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture));

            if (rows.Count < BatchSize) break;
        }
        return viewable;
    }

    private const int BatchSize = 5000;

    private static void CollectReferencedFids(PowerBase.Application.Reports.FilterGroup? group, HashSet<long> fids)
    {
        if (group?.Nodes == null) return;
        foreach (var node in group.Nodes)
        {
            if (node.Condition != null)
            {
                fids.Add(node.Condition.FieldId);
                if (node.Condition.ValueFieldId.HasValue) fids.Add(node.Condition.ValueFieldId.Value);
            }
            if (node.Group != null) CollectReferencedFids(node.Group, fids);
        }
    }
}
