using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// What a runtime ("Not allowed", never stored) calculated field's value depends on — decides how it can be cached
/// (PLAN_Runtime_Field_Cache.md §3).
/// </summary>
public enum RuntimeFieldKind
{
    /// <summary>Data only: one cached value per record, shared by every user (kind D).</summary>
    Shared,
    /// <summary>The viewer only, the same for every record (e.g. <c>UserToEmail(User())</c>): worked out once per user and passed to SQL
    /// as a constant, no per-record cache (kind A).</summary>
    UserConstant,
    /// <summary>The viewer and the record (e.g. <c>[Assigned To] = User()</c>, a summary with an "is current user" criterion): one cached
    /// value per record per user (kind B).</summary>
    UserPerRecord,
    /// <summary>Moves on its own or per request (<c>Now()</c>, <c>Rurl()</c>, a criterion that asks the viewer): never cached, always the
    /// dynamic path (kind C, decision D4).</summary>
    Volatile
}

/// <summary>How one runtime field's value is made.</summary>
/// <param name="ReadsTables">Every table whose rows the value reads (its own, a lookup's parent, a summary's children, and theirs in turn):
/// a write in one of them makes cached values stale (decision D1).</param>
/// <param name="ReadsUnlistedTables">It reads tables that cannot be listed up front (<c>GetRecords()</c> family, a field picked per record,
/// an app variable): any write in the app makes it stale.</param>
/// <param name="ReadsUserDirectory">It reads the user directory (<c>UserToName()</c>…): a user's name / e-mail change makes it stale.</param>
/// <param name="Daily">It uses <c>Today()</c> or a relative-date criterion: rebuilt after midnight UTC.</param>
public sealed record RuntimeFieldInfo(FieldKey Key, string Name, RuntimeFieldKind Kind, IReadOnlySet<long> ReadsTables,
    bool ReadsUnlistedTables, bool ReadsUserDirectory, bool Daily);

/// <summary>A runtime field a report filters or groups on (Group 1: cached in the background).</summary>
/// <param name="FilterReports">Report ids that filter on it (filter tree, legacy filters, dynamic filters).</param>
/// <param name="GroupReports">Report ids that group on it (table group levels, summary rows, chart series).</param>
/// <param name="InRoleFilter">A role's record filter uses it (it filters every report of the table).</param>
public sealed record RuntimeFieldUsage(RuntimeFieldInfo Field, IReadOnlySet<long> FilterReports, IReadOnlySet<long> GroupReports, bool InRoleFilter);

/// <summary>A report sort on a runtime field: not offered any more, skipped silently at run time (decisions D2 / D6).</summary>
public sealed record RuntimeSortUse(long ReportId, FieldKey Key);

/// <summary>The scan of one app.</summary>
/// <param name="Group1">Runtime fields used in a filter or group by: cached in the background (kinds Shared / UserPerRecord), or folded
/// into SQL (UserConstant). Volatile ones are listed too, so callers can see them, but are never cached.</param>
/// <param name="RuntimeSorts">Sorts on runtime fields (P3 skips them).</param>
/// <param name="UnreadableReports">Reports whose definition could not be read (skipped).</param>
/// <remarks>Every runtime field that is not in <see cref="Group1"/> is Group 2: worked out for the page rows only.</remarks>
public sealed record RuntimeFieldScan(IReadOnlyList<RuntimeFieldUsage> Group1, IReadOnlyList<RuntimeSortUse> RuntimeSorts,
    IReadOnlyList<long> UnreadableReports)
{
    public bool IsGroup1(FieldKey key) => Group1.Any(u => u.Field.Key == key);
}

/// <summary>
/// Finds, for one app, the runtime calculated fields (MaterializeMode = Not allowed) its reports and role filters filter or group on, and
/// works out each one's <see cref="RuntimeFieldKind"/> and the tables it reads (PLAN_Runtime_Field_Cache.md §4.1, phase P1). Pure: the
/// caller loads the schema, the reports and the role filters. Sorts are reported separately (decision D2), columns are ignored (Group 2).
/// </summary>
public static class RuntimeFieldUsageScanner
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static readonly Regex VolatileCall = Call("Now", "Rurl");
    private static readonly Regex UserCall = Call("User", "UserRoles", "UserID");
    private static readonly Regex UserDirectoryCall = Call("UserToID", "UserToName", "UserToEmail");
    private static readonly Regex UnlistedCall = Call("GetRecords", "GetRecord", "GetRecordByUniqueField", "SumValues", "GetFieldValues");
    private static readonly Regex TodayCall = Call("Today");

    private static readonly HashSet<string> DateValueModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "today", "yesterday", "tomorrow", "pastDays", "futureDays", "duringCurrent", "duringPrevious", "duringNext"
    };

    private static Regex Call(params string[] names) =>
        new(@"\b(" + string.Join("|", names) + @")\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <param name="schema">Every field of the app (other apps' tables a lookup may reach are welcome too).</param>
    /// <param name="reports">The app's reports (deleted ones are skipped).</param>
    /// <param name="roleFilters">Each role's record filter, with the table it applies to.</param>
    public static RuntimeFieldScan Scan(ComputeSchema schema, IEnumerable<Report> reports, IEnumerable<(long TableId, FilterGroup Filter)>? roleFilters = null)
    {
        var analyzer = new KindAnalyzer(schema);
        var filterUse = new Dictionary<FieldKey, HashSet<long>>();
        var groupUse = new Dictionary<FieldKey, HashSet<long>>();
        var roleUse = new HashSet<FieldKey>();
        var sorts = new List<RuntimeSortUse>();
        var unreadable = new List<long>();

        bool IsRuntime(long tableId, long? fid, out FieldKey key)
        {
            key = default;
            if (fid is not long f || f is < 1 or > int.MaxValue) return false;
            key = new FieldKey(tableId, (int)f);
            return schema.Field(tableId, (int)f) is { } field && IsRuntimeField(field);
        }

        void Add(Dictionary<FieldKey, HashSet<long>> map, long tableId, long? fid, long reportId)
        {
            if (!IsRuntime(tableId, fid, out var key)) return;
            if (!map.TryGetValue(key, out var set)) map[key] = set = [];
            set.Add(reportId);
        }

        foreach (var report in reports)
        {
            if (report.IsDeleted) continue;
            ReportDefinition? d;
            try { d = string.IsNullOrWhiteSpace(report.Definition) ? new ReportDefinition() : JsonSerializer.Deserialize<ReportDefinition>(report.Definition, Json); }
            catch (JsonException) { d = null; }
            if (d is null) { unreadable.Add(report.Id); continue; }

            var t = report.AppTableId;
            foreach (var fid in FilterFids(d.FilterTree)) Add(filterUse, t, fid, report.Id);
            foreach (var filter in d.Filters) Add(filterUse, t, filter.FieldId, report.Id);
            foreach (var fid in d.CustomDynamicFilterFields) Add(filterUse, t, fid, report.Id);
            foreach (var item in d.CustomDynamicFilterItems) Add(filterUse, t, item.FieldId, report.Id);

            foreach (var level in d.TableSortGroup.Where(l => l.IsGroup)) Add(groupUse, t, level.FieldId, report.Id);
            Add(groupUse, t, d.GroupByFieldId, report.Id);
            foreach (var level in d.RowGroupLevels) Add(groupUse, t, level.FieldId, report.Id);
            Add(groupUse, t, d.Chart?.SeriesFieldId, report.Id);

            var sorted = new HashSet<FieldKey>();
            foreach (var fid in d.TableSortGroup.Where(l => !l.IsGroup).Select(l => (long?)l.FieldId)
                         .Concat(d.SortFields.Select(s => (long?)s.FieldId)).Append(d.SortFieldId))
                if (IsRuntime(t, fid, out var key) && sorted.Add(key)) sorts.Add(new RuntimeSortUse(report.Id, key));
        }

        foreach (var (tableId, filter) in roleFilters ?? [])
            foreach (var fid in FilterFids(filter))
                if (IsRuntime(tableId, fid, out var key)) roleUse.Add(key);

        var keys = filterUse.Keys.Concat(groupUse.Keys).Concat(roleUse).Distinct()
            .OrderBy(k => k.TableId).ThenBy(k => k.Fid);
        var group1 = keys.Select(k => new RuntimeFieldUsage(
                analyzer.Info(k),
                filterUse.GetValueOrDefault(k) ?? [],
                groupUse.GetValueOrDefault(k) ?? [],
                roleUse.Contains(k)))
            .ToList();
        return new RuntimeFieldScan(group1, sorts, unreadable);
    }

    /// <summary>A calculated field that can never be stored: it is worked out on every read today.</summary>
    public static bool IsRuntimeField(AppField field) =>
        field.Fid is not null && !field.IsDeleted && PhysicalNaming.IsComputedTypeCode(field.TypeCode)
        && field.MaterializeMode == MaterializeModes.NotAllowed;

    /// <summary>The kind and dependencies of one field (also for fields no report uses: P4 / P5 need them).</summary>
    public static RuntimeFieldInfo Describe(ComputeSchema schema, FieldKey key) => new KindAnalyzer(schema).Info(key);

    /// <summary>Every field a filter condition names: its own field, and the other field it compares to.</summary>
    private static IEnumerable<long?> FilterFids(FilterGroup? group)
    {
        if (group is null) yield break;
        var stack = new Stack<FilterGroup>();
        stack.Push(group);
        while (stack.Count > 0)
            foreach (var node in stack.Pop().Nodes)
            {
                if (node.Group is { } g) stack.Push(g);
                if (node.Condition is not { } c) continue;
                yield return c.FieldId;
                if (string.Equals(c.ValueMode, "field", StringComparison.OrdinalIgnoreCase)) yield return c.ValueFieldId;
            }
    }

    /// <summary>Works a field's kind out through what it reads, memoised; a cycle counts as data only (the read path refuses cycles anyway).</summary>
    private sealed class KindAnalyzer(ComputeSchema schema)
    {
        private readonly Dictionary<FieldKey, Node> _done = new();
        private readonly HashSet<FieldKey> _visiting = new();

        private sealed class Node
        {
            public bool Volatile, User, PerRecord, Unlisted, Directory, Daily;
            public readonly HashSet<long> Tables = new();

            public void Absorb(Node input)
            {
                Volatile |= input.Volatile; User |= input.User; PerRecord |= input.PerRecord;
                Unlisted |= input.Unlisted; Directory |= input.Directory; Daily |= input.Daily;
                Tables.UnionWith(input.Tables);
            }

            public RuntimeFieldKind Kind =>
                Volatile ? RuntimeFieldKind.Volatile
                : User && PerRecord ? RuntimeFieldKind.UserPerRecord
                : User ? RuntimeFieldKind.UserConstant
                : RuntimeFieldKind.Shared;
        }

        public RuntimeFieldInfo Info(FieldKey key)
        {
            var n = Analyze(key);
            var name = schema.Field(key.TableId, key.Fid)?.Name ?? key.ToString();
            return new RuntimeFieldInfo(key, name, n.Kind, n.Tables, n.Unlisted, n.Directory, n.Daily);
        }

        /// <summary>A plain field read by a calculated one: the value is the record's own, so it varies per record.</summary>
        private static Node Plain(long tableId)
        {
            var n = new Node { PerRecord = true };
            n.Tables.Add(tableId);
            return n;
        }

        private Node Analyze(FieldKey key)
        {
            if (_done.TryGetValue(key, out var known)) return known;
            var field = schema.Field(key.TableId, key.Fid);
            if (key.Fid is >= 1 and <= 5 || field is null || !PhysicalNaming.IsComputedTypeCode(field.TypeCode)) return Plain(key.TableId);
            if (!_visiting.Add(key)) return Plain(key.TableId);
            try
            {
                var n = field.TypeCode switch
                {
                    "Lookup" => Lookup(field),
                    "Summary" => Summary(field),
                    _ => Formula(field, key)
                };
                _done[key] = n;
                return n;
            }
            finally { _visiting.Remove(key); }
        }

        private Node Lookup(AppField field)
        {
            var n = new Node { PerRecord = true };   // each record follows its own reference
            n.Tables.Add(field.AppTableId);
            if (FormulaTypeMap.ParseLookupSettings(field.Settings) is { SourceTableId: long parent, SourceFid: int src })
            {
                n.Tables.Add(parent);
                n.Absorb(Analyze(new FieldKey(parent, src)));
            }
            return n;
        }

        private Node Summary(AppField field)
        {
            var n = new Node { PerRecord = true };   // each parent aggregates its own children
            n.Tables.Add(field.AppTableId);
            var s = FormulaTypeMap.ParseSummarySettings(field.Settings);
            if (s is not { ChildTableId: long child }) return n;
            n.Tables.Add(child);
            foreach (var read in new[] { s.TargetFid, s.SortFid })
                if (read is int r) n.Absorb(Analyze(new FieldKey(child, r)));
            if (string.IsNullOrWhiteSpace(s.FilterTree)) return n;

            FilterGroup? filter;
            try { filter = JsonSerializer.Deserialize<FilterGroup>(s.FilterTree, Json); }
            catch (JsonException) { return n; }
            var stack = new Stack<FilterGroup>();
            if (filter is not null) stack.Push(filter);
            while (stack.Count > 0)
                foreach (var node in stack.Pop().Nodes)
                {
                    if (node.Group is { } g) stack.Push(g);
                    if (node.Condition is not { } c) continue;
                    if (c.Operator is "isCurrentUser" or "isNotCurrentUser") n.User = true;
                    var mode = c.ValueMode?.Trim();
                    if (string.Equals(mode, "ask", StringComparison.OrdinalIgnoreCase)) n.Volatile = true;
                    if ((!string.IsNullOrEmpty(mode) && DateValueModes.Contains(mode)) || c.Operator is "during" or "notDuring") n.Daily = true;
                    if (c.FieldId is >= 1 and <= int.MaxValue) n.Absorb(Analyze(new FieldKey(child, (int)c.FieldId)));
                    if (c.ValueFieldId is long other and >= 1 and <= int.MaxValue)
                    {
                        var onParent = string.Equals(mode, "parentField", StringComparison.OrdinalIgnoreCase);
                        n.Absorb(Analyze(new FieldKey(onParent ? field.AppTableId : child, (int)other)));
                    }
                }
            return n;
        }

        private Node Formula(AppField field, FieldKey key)
        {
            var n = new Node();
            n.Tables.Add(field.AppTableId);
            var expression = FormulaTypeMap.ExpressionAndType(field.TypeCode, field.Settings)?.Expression;
            if (string.IsNullOrEmpty(expression)) return n;
            if (VolatileCall.IsMatch(expression)) n.Volatile = true;
            if (UserCall.IsMatch(expression)) n.User = true;
            if (UserDirectoryCall.IsMatch(expression)) { n.User = true; n.Directory = true; }
            if (UnlistedCall.IsMatch(expression)) n.Unlisted = true;
            if (TodayCall.IsMatch(expression)) n.Daily = true;

            var info = FormulaAnalysis.Analyze(field, schema.FieldsOf(field.AppTableId));
            if (info is null) return n;
            if (info.UsesVariables || info.UsesDynamicFieldReference) { n.Unlisted = true; n.PerRecord = true; }
            foreach (var read in info.Reads.Distinct())
                if (read != key.Fid && read is >= 1 and <= int.MaxValue) n.Absorb(Analyze(new FieldKey(field.AppTableId, (int)read)));
            return n;
        }
    }
}
