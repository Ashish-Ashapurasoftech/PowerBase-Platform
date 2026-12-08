using System;
using System.Collections.Generic;
using System.Linq;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// Phase P4 of PLAN_Runtime_Field_Cache.md: a filter condition on a <see cref="RuntimeFieldKind.UserConstant"/> formula (its value depends
/// on the viewer only, e.g. <c>UserToEmail(User())</c>) has the same answer for every record. Its value is worked out once for the viewer,
/// the condition is answered in C#, and it is replaced by an always-true / always-false condition on Record ID# — plain SQL. The report
/// then no longer takes the in-memory path for it (no 50,000-row read, no per-record formula).
/// </summary>
public static class UserConstantFolder
{
    /// <summary>Record ID#: every record has one, so "is not empty" is always true and "is empty" always false — both plain SQL.</summary>
    private const long RecordIdFid = 3;

    /// <summary>Operators answered by the viewer at read time (not from the value alone): left to the dynamic path.</summary>
    private static readonly HashSet<string> ViewerOperators = new(StringComparer.OrdinalIgnoreCase) { "isCurrentUser", "isNotCurrentUser" };

    /// <summary>The Fids of the user-constant formulas the tree's conditions compare to a literal value (nothing else is folded).</summary>
    public static IReadOnlySet<long> Targets(FilterGroup? tree, IReadOnlyList<AppField> allFields, long tableId, long appId)
    {
        var result = new HashSet<long>();
        if (tree is null) return result;
        var formulas = allFields.Where(f => f.Fid.HasValue && f.AppTableId == tableId && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings)).ToList();
        if (formulas.Count == 0) return result;

        ComputeSchema? schema = null;
        var kinds = new Dictionary<long, bool>();
        foreach (var c in Conditions(tree))
        {
            if (!Foldable(c) || Resolve(c.FieldId, formulas) is not { } field) continue;
            var fid = (long)field.Fid!.Value;
            if (!kinds.TryGetValue(fid, out var constant))
            {
                schema ??= new ComputeSchema(allFields.Where(f => f.AppTableId == tableId).ToList(),
                    new Dictionary<long, long> { [tableId] = appId }, new HashSet<long>());
                kinds[fid] = constant = RuntimeFieldUsageScanner.Describe(schema, new FieldKey(tableId, field.Fid!.Value)).Kind == RuntimeFieldKind.UserConstant;
            }
            if (constant) result.Add(fid);
        }
        return result;
    }

    /// <summary>The tree with every condition on a <paramref name="targets"/> field answered from <paramref name="values"/> (the viewer's
    /// value of each, by Fid). Returns the same instance when nothing changed.</summary>
    public static FilterGroup? Fold(FilterGroup? tree, IReadOnlySet<long> targets, IReadOnlyDictionary<long, object?> values, IReadOnlyList<AppField> allFields)
    {
        if (tree is null || targets.Count == 0) return tree;
        var byKey = allFields.Where(f => f.Fid is int fid && targets.Contains(fid))
            .SelectMany(f => new[] { ((long)f.Fid!.Value, f), (f.Id, f) })
            .GroupBy(p => p.Item1).ToDictionary(g => g.Key, g => g.First().f);
        if (byKey.Count == 0) return tree;
        var probe = (Row: (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(), Computed: values);
        return FoldGroup(tree, byKey, probe, allFields);
    }

    private static FilterGroup FoldGroup(FilterGroup group, Dictionary<long, AppField> byKey,
        (IReadOnlyDictionary<string, object?> Row, IReadOnlyDictionary<long, object?> Computed) probe, IReadOnlyList<AppField> allFields)
    {
        List<FilterNode>? nodes = null;
        for (var i = 0; i < group.Nodes.Count; i++)
        {
            var node = group.Nodes[i];
            FilterNode replacement = node;
            if (node.Group is { } g)
            {
                var folded = FoldGroup(g, byKey, probe, allFields);
                if (!ReferenceEquals(folded, g)) replacement = new FilterNode { Group = folded };
            }
            else if (node.Condition is { } c && Foldable(c) && byKey.TryGetValue(c.FieldId, out var field))
            {
                // Answer it exactly as the in-memory path would, on the viewer's value (the condition is written against the field's Fid).
                var asFid = Clone(c, field.Fid!.Value);
                var matches = FormulaFilterSorter.ApplyFormulaFilters([probe],
                    new FilterGroup { Nodes = [new FilterNode { Condition = asFid }] }, allFields).Count == 1;
                replacement = new FilterNode { Condition = new FilterCondition { FieldId = RecordIdFid, Operator = matches ? "isNotEmpty" : "isEmpty" } };
            }
            if (ReferenceEquals(replacement, node)) continue;
            nodes ??= [.. group.Nodes];
            nodes[i] = replacement;
        }
        return nodes is null ? group : new FilterGroup { Logic = group.Logic, Nodes = nodes };
    }

    private static bool Foldable(FilterCondition c) =>
        !ViewerOperators.Contains(c.Operator)
        && (string.IsNullOrEmpty(c.ValueMode) || string.Equals(c.ValueMode, "literal", StringComparison.OrdinalIgnoreCase));

    private static AppField? Resolve(long key, List<AppField> formulas) =>
        formulas.FirstOrDefault(f => f.Fid == key) ?? formulas.FirstOrDefault(f => f.Id == key);

    private static FilterCondition Clone(FilterCondition c, int fid)
    {
        var copy = (FilterCondition)c.GetType().GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(c, null)!;
        copy.FieldId = fid;
        return copy;
    }

    private static IEnumerable<FilterCondition> Conditions(FilterGroup group)
    {
        var stack = new Stack<FilterGroup>();
        stack.Push(group);
        while (stack.Count > 0)
            foreach (var node in stack.Pop().Nodes)
            {
                if (node.Group is { } g) stack.Push(g);
                if (node.Condition is { } c) yield return c;
            }
    }
}
