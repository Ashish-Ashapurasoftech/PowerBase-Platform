using System.Globalization;
using PowerBase.Domain.Entities;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;

namespace PowerBase.Application.Pipelines;

/// <summary>How Quickbase puts text in order for greater / less than, in a query (a Search Records step, a trigger's up-front filter):
/// the Unicode collation at primary strength. Case and accents do not count ("abc" = "ABC"), punctuation does and comes first
/// (space, _ - , ; : ! ? . ' " ( ) [ ] { } @ * / \ &amp; # % ` ^ + &lt; = &gt; | ~ $, then digits, then letters), and digits are
/// characters, not numbers ("10" &lt; "2"). A blank value is the lowest of all: "less than 5" holds for it.
/// Measured on Quickbase app Test, table "Text Sort Probe" (2026-12-09).</summary>
public static class PipelineQuickbaseTextOrder
{
    private const CompareOptions Options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace
        | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;

    public static int Compare(string? left, string? right) =>
        CultureInfo.InvariantCulture.CompareInfo.Compare(left ?? string.Empty, right ?? string.Empty, Options);

    /// <summary>gt / gte / lt / lte (the search tree's operators), or null for any other operator.</summary>
    public static bool? Evaluate(string op, string? left, string? right)
    {
        if (op is not ("gt" or "gte" or "lt" or "lte")) return null;
        var c = Compare(left, right);
        return op switch { "gt" => c > 0, "gte" => c >= 0, "lt" => c < 0, _ => c <= 0 };
    }

    /// <summary>A field whose stored value is plain text to Quickbase (Text, Multi-line, Email, Phone, Url, Single select) — not a list.</summary>
    public static bool IsTextField(AppField? field) =>
        field != null && !PhysicalNaming.IsComputedTypeCode(field.TypeCode)
        && field.TypeCode is "Text" or "TextMultiLine" or "Email" or "Phone" or "Url" or "SingleSelect";

    /// <summary>The first greater / less than condition on a plain text field in the tree, or null. Quickbase's Search Records step
    /// cannot run one: it fails with "Validation error: Invalid literal for Decimal: '5'" whatever the value (Test app, 2026-12-09).</summary>
    public static FilterCondition? FirstOrderedTextCondition(IReadOnlyList<AppField> fields, FilterGroup? tree)
    {
        var fids = OrderedTextFids(fields, tree);
        if (fids.Count == 0 || tree == null) return null;
        FilterCondition? Find(FilterGroup g)
        {
            foreach (var n in g.Nodes)
            {
                if (n.Condition is { } c && fids.Contains(c.FieldId) && c.Operator is "gt" or "gte" or "lt" or "lte"
                    && string.IsNullOrWhiteSpace(c.SubField) && !string.Equals(c.ValueMode, "field", StringComparison.OrdinalIgnoreCase))
                    return c;
                if (n.Group != null && Find(n.Group) is { } inner) return inner;
            }
            return null;
        }
        return Find(tree);
    }

    /// <summary>Quickbase's error for <see cref="FirstOrderedTextCondition"/>.</summary>
    public static string SearchStepError(FilterCondition c) => $"Validation error: Invalid literal for Decimal: '{c.Value}'";

    /// <summary>The fids of plain text fields that a greater / less than condition in the tree compares: SQL Server's collation
    /// does not order text as Quickbase does, so these conditions are matched in memory (PipelineComputedFilter).</summary>
    public static HashSet<long> OrderedTextFids(IReadOnlyList<AppField> fields, FilterGroup? tree)
    {
        var result = new HashSet<long>();
        if (tree == null) return result;
        var byFid = fields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
        void Walk(FilterGroup g)
        {
            foreach (var n in g.Nodes)
            {
                if (n.Group != null) Walk(n.Group);
                if (n.Condition is { } c && c.Operator is "gt" or "gte" or "lt" or "lte" && string.IsNullOrWhiteSpace(c.SubField)
                    && !string.Equals(c.ValueMode, "field", StringComparison.OrdinalIgnoreCase)
                    && byFid.TryGetValue(c.FieldId, out var f) && IsTextField(f))
                    result.Add(c.FieldId);
            }
        }
        Walk(tree);
        return result;
    }
}
