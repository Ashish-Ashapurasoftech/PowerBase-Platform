using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.Reports;

/// <summary>
/// Works out, from the report's own definition and the table's own field list, which fields a run really needs, so a report does not
/// read, decrypt, project or evaluate the other fields of the table on every batch. Nothing here names a table, a field or a field type
/// of a particular app: the answer comes from the report's group-by levels, series, aggregations and filter conditions, and from what
/// the formulas among those read (<see cref="IFormulaProjector.GetFormulaDependencies"/>).
/// The Table report path uses the same three field lists (<see cref="FieldsToRead"/>, <see cref="FieldsToProject"/>,
/// <see cref="FieldsForFormulas"/>); the Summary / Chart in-memory path now does too.
/// </summary>
public static class ReportFieldPruning
{
    /// <summary>
    /// The Fids of the fields a Summary / Chart run uses: the group-by levels, the crosstab series, the aggregated fields, every field a
    /// filter condition reads (the condition's own field and, in "field" value mode, the one it compares to) and, for the formulas
    /// among those, every field they read in turn. Null when a formula's reads cannot be listed up front (or the answer is not
    /// trusted): the caller must then use every field, exactly as before.
    /// </summary>
    public static IReadOnlySet<long>? UsedFids(
        IReadOnlyList<AppField> allFields,
        IEnumerable<AppField> groupByFields,
        AppField? seriesField,
        IEnumerable<SummaryAggregation> aggregations,
        FilterGroup? filterTree,
        IFormulaProjector formulaProjector)
    {
        var named = new HashSet<long>();
        foreach (var g in groupByFields)
            if (g.Fid.HasValue) named.Add(g.Fid.Value);
        if (seriesField?.Fid is int seriesFid) named.Add(seriesFid);
        foreach (var a in aggregations) named.Add(a.FieldId);
        foreach (var id in SummaryEncryptionGuard.ConditionFieldIds(filterTree)) named.Add(id);

        // A condition or aggregation may name its field by Id rather than Fid, so both are matched (over-matching only keeps a field
        // that was not needed, never drops one that was).
        var used = allFields
            .Where(f => f.Fid.HasValue && (named.Contains(f.Fid.Value) || named.Contains(f.Id)))
            .Select(f => (long)f.Fid!.Value)
            .ToHashSet();

        var formulaFids = allFields
            .Where(f => f.Fid is int fid && used.Contains(fid) && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings))
            .Select(f => (long)f.Fid!.Value)
            .ToList();
        if (formulaFids.Count > 0)
        {
            var dependencies = formulaProjector.GetFormulaDependencies(allFields, formulaFids);
            // The dependency set always holds the formulas it started from; one that does not is not trusted (the same rule
            // CopyRecordsExecutor applies to its own projection).
            if (dependencies is null || !formulaFids.All(dependencies.Contains)) return null;
            used.UnionWith(dependencies);
        }
        return used;
    }

    /// <summary>The fields the formula projector is given: every non-formula field (what a formula reads) and only the formulas the
    /// report uses (<paramref name="used"/>) — not every formula of the table, some of which read other tables per record.</summary>
    public static IReadOnlyList<AppField> FieldsForFormulas(IReadOnlyList<AppField> allFields, IReadOnlySet<long>? used) =>
        used is null
            ? allFields
            : allFields.Where(f => !FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings) || (f.Fid.HasValue && used.Contains(f.Fid.Value))).ToList();

    /// <summary>The fields the relational projector is given: it works out each Reference, Lookup and Summary among them for the rows
    /// read, a query each — so only those the report uses. A Summary the report does not use is a query it does not run per batch.</summary>
    public static IReadOnlyList<AppField> FieldsToProject(IReadOnlyList<AppField> allFields, IReadOnlySet<long>? used) =>
        used is null
            ? allFields
            : allFields.Where(f => f.TypeCode is not ("Reference" or "Lookup" or "Summary") || (f.Fid.HasValue && used.Contains(f.Fid.Value))).ToList();

    /// <summary>The fields whose columns are read (and decrypted): the stored fields the report uses, the reference column each Lookup it
    /// uses pulls its value through, and the "(original)" text a Reference it uses falls back to. Every column when it uses a field
    /// whose reads can't be listed — a formula's that can't be compiled, a Report Link, an Action Button.</summary>
    public static IReadOnlyList<AppField> FieldsToRead(IReadOnlyList<AppField> allFields, IReadOnlySet<long>? used)
    {
        if (used is null) return allFields;
        var byFid = allFields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
        var read = new HashSet<long>(used);
        foreach (var fid in used)
        {
            if (!byFid.TryGetValue(fid, out var field)) continue;
            if (PhysicalNaming.IsComputedTypeCode(field.TypeCode) && field.TypeCode is not ("Lookup" or "Summary")
                && !FormulaTypeMap.IsFormulaComputed(field.TypeCode, field.Settings))
                return allFields;
            if (field.TypeCode == "Lookup" && FormulaTypeMap.ParseLookupSettings(field.Settings)?.ReferenceFid is int referenceFid)
                read.Add(referenceFid);
            if (field.TypeCode == "Reference" && FormulaTypeMap.ParseReferenceSettings(field.Settings)?.OriginalFid is int originalFid)
                read.Add(originalFid);
        }
        return allFields.Where(f => f.IsSystem || (f.Fid.HasValue && read.Contains(f.Fid.Value))).ToList();
    }
}
