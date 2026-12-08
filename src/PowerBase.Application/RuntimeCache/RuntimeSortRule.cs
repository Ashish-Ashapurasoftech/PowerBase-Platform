using System.Collections.Generic;
using System.Linq;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Commands.CreateReport;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// Decision D2 / D6 (PLAN_Runtime_Field_Cache.md, phase P3): a runtime field (a calculated field that can never be stored) cannot be
/// sorted on. A sort on one is dropped silently — at run time for existing reports and header clicks, and when a report is saved.
/// Group levels are kept: grouping on a runtime field is allowed (it is cached in the background).
/// </summary>
public static class RuntimeSortRule
{
    /// <summary>Every key a sort may name a runtime field by (its Fid, or its Id).</summary>
    /// <param name="runtimeFieldIds">AppField.Id of the runtime fields (IMaterializedFieldState.RuntimeFieldIdsAsync).</param>
    public static HashSet<long> Keys(IEnumerable<AppField> fields, IReadOnlySet<long> runtimeFieldIds)
    {
        var keys = new HashSet<long>();
        if (runtimeFieldIds.Count == 0) return keys;
        foreach (var f in fields)
        {
            if (!runtimeFieldIds.Contains(f.Id)) continue;
            keys.Add(f.Id);
            if (f.Fid is int fid) keys.Add(fid);
        }
        return keys;
    }

    /// <summary>The sorts without those on a runtime field (the same list when there are none).</summary>
    public static IReadOnlyList<SortSpec> Without(IReadOnlyList<SortSpec> sorts, IReadOnlySet<long> runtimeKeys) =>
        runtimeKeys.Count == 0 || !sorts.Any(s => runtimeKeys.Contains(s.FieldId)) ? sorts : sorts.Where(s => !runtimeKeys.Contains(s.FieldId)).ToList();

    /// <summary>Removes, in place, the sort-only levels and legacy sorts on a runtime field from a report being saved.</summary>
    public static void StripFromSave(List<SortSpec>? sortFields, List<SortGroupLevelCommand>? tableSortGroup, IReadOnlySet<long> runtimeKeys)
    {
        if (runtimeKeys.Count == 0) return;
        sortFields?.RemoveAll(s => runtimeKeys.Contains(s.FieldId));
        tableSortGroup?.RemoveAll(l => !l.IsGroup && runtimeKeys.Contains(l.FieldId));
    }
}
