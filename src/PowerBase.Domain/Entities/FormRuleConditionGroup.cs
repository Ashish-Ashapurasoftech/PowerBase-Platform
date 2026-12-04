using System.Text.Json;
using System.Text.Json.Serialization;

namespace PowerBase.Domain.Entities;

/// <summary>A subset of a form rule's conditions ("and any of these conditions are true"), like
/// Quickbase's nested condition sets. A condition belongs to the group named by its GroupKey
/// (null = the rule's top-level list); a group belongs to its ParentKey (null = top level).
/// Conditions and groups of the same parent share one DisplayOrder space. The top level's
/// all/any stays FormRule.ConditionLogic. See migration 108.</summary>
public sealed record FormRuleConditionGroup(string Key, string? ParentKey, string Logic, int DisplayOrder);

public static class FormRuleConditionTree
{
    /// <summary>The top-level list plus two levels of subsets, as in Quickbase.</summary>
    public const int MaxDepth = 3;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IReadOnlyList<FormRuleConditionGroup> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<FormRuleConditionGroup>>(json, Json)?
                .Where(g => !string.IsNullOrWhiteSpace(g.Key)).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string? Serialize(IReadOnlyList<FormRuleConditionGroup>? groups) =>
        groups is null || groups.Count == 0 ? null : JsonSerializer.Serialize(groups, Json);

    /// <summary>How deep a group sits: a group at the top level is 2, its subset 3. 0 = unknown key or a cycle.</summary>
    public static int DepthOf(string key, IReadOnlyList<FormRuleConditionGroup> groups)
    {
        var byKey = groups.GroupBy(g => g.Key).ToDictionary(x => x.Key, x => x.First());
        var depth = 1;
        string? current = key;
        var seen = new HashSet<string>();
        while (current is not null)
        {
            if (!byKey.TryGetValue(current, out var g) || !seen.Add(current)) return 0;
            depth++;
            current = g.ParentKey;
        }
        return depth;
    }

    /// <summary>Null when the groups are well formed; otherwise why not (unknown parent, cycle, too deep, duplicate key).</summary>
    public static string? Validate(IReadOnlyList<FormRuleConditionGroup> groups, IEnumerable<string?> conditionGroupKeys)
    {
        var keys = new HashSet<string>();
        foreach (var g in groups)
        {
            if (!keys.Add(g.Key)) return $"Condition group '{g.Key}' appears twice.";
            if (g.Logic is not ("all" or "any")) return $"Condition group '{g.Key}' must be 'all' or 'any'.";
        }
        foreach (var g in groups)
        {
            if (g.ParentKey is not null && !keys.Contains(g.ParentKey)) return $"Condition group '{g.Key}' has an unknown parent.";
            var depth = DepthOf(g.Key, groups);
            if (depth == 0) return $"Condition group '{g.Key}' is inside itself.";
            if (depth > MaxDepth) return "Condition subsets can be nested only two levels deep.";
        }
        foreach (var k in conditionGroupKeys)
            if (k is not null && !keys.Contains(k)) return $"A condition is in an unknown group '{k}'.";
        return null;
    }

    /// <summary>Combines each condition's result through the groups. A condition in an unknown group
    /// counts at the top level; an empty subset is left out (it neither passes nor fails the rule).</summary>
    public static bool Evaluate<T>(
        string rootLogic,
        IReadOnlyList<FormRuleConditionGroup> groups,
        IReadOnlyList<T> conditions,
        Func<T, string?> groupKeyOf,
        Func<T, int> orderOf,
        Func<T, bool> isMet)
    {
        if (conditions.Count == 0) return true;
        if (groups.Count == 0)
            return rootLogic == "all" ? conditions.All(isMet) : conditions.Any(isMet);

        var known = groups.Select(g => g.Key).ToHashSet();
        return EvaluateNode(null, rootLogic, 1) ?? true;

        bool? EvaluateNode(string? key, string logic, int depth)
        {
            var items = new List<(int Order, Func<bool?> Result)>();
            foreach (var c in conditions)
            {
                var k = groupKeyOf(c);
                if (k is not null && !known.Contains(k)) k = null;
                if (k == key) items.Add((orderOf(c), () => isMet(c)));
            }
            if (depth < 10) // saved groups are at most MaxDepth deep; this only stops a bad cycle
                foreach (var g in groups.Where(g => g.ParentKey == key && g.Key != key))
                    items.Add((g.DisplayOrder, () => EvaluateNode(g.Key, g.Logic, depth + 1)));

            var results = items.OrderBy(i => i.Order).Select(i => i.Result()).Where(r => r.HasValue).Select(r => r!.Value).ToList();
            if (results.Count == 0) return null;
            return logic == "all" ? results.All(r => r) : results.Any(r => r);
        }
    }
}
