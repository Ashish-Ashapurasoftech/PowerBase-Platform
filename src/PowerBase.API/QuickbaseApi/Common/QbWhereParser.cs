using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using PowerBase.Application.Reports;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Turns a Quickbase query string (<c>{6.EX.'hello'}AND{7.GT.'3'}</c>) into our fid-based <see cref="FilterGroup"/>.
/// Parsing is done by the existing <see cref="QblCriteriaTranslator"/> (called, not changed); field ids are kept
/// as-is because our fids use Quickbase numbering.
/// </summary>
public static class QbWhereParser
{
    /// <param name="isTimestamp">Which fids are Date / Time fields: a date or wall-clock value on them is read the way
    /// Quickbase reads it — a plain date means that whole day, both in the app's time zone (<paramref name="zone"/>).</param>
    /// <param name="typeOf">Quickbase field type per fid (timestamp / multitext / phone get Quickbase's own comparison rules).</param>
    public static FilterGroup Parse(string where, ISet<int> knownFids, Func<long, string?>? typeOf, TimeZoneInfo? zone)
    {
        _types.Value = typeOf;
        _zone.Value = zone;
        FilterGroup tree;
        try { tree = ParseCore(where, knownFids, typeOf, zone); }
        finally { _types.Value = null; _zone.Value = null; }
        if (typeOf is null) return tree;
        ZoneTimestamps(tree, fid => typeOf(fid) == "timestamp", zone ?? TimeZoneInfo.Utc);
        TypedValues(tree, typeOf);
        return tree;
    }

    /// <summary>Only the digits of a phone number: Quickbase compares phone values digit by digit ("(555) 010-0" = "555-0100").</summary>
    public static string PhoneDigits(string? value) => new((value ?? "").Where(char.IsDigit).ToArray());

    /// <summary>
    /// Multi-select text (live realm): a ';' list is a set — EX / XEX compare the whole set in any order, HAS needs every listed
    /// choice, XHAS holds unless all are there. Phone: both sides compared by their digits (the stored side is read that way
    /// in memory, see <see cref="V1.Services.QbRecordService"/>).
    /// </summary>
    public static void TypedValues(FilterGroup group, Func<long, string?> typeOf)
    {
        foreach (var node in group.Nodes)
        {
            // Phone XEX with a value without digits ('zz') = every non-blank phone (live realm); XEX arrives as (ne OR isEmpty).
            if (node.Group is { Logic: "OR", Nodes.Count: 2 } pg
                && pg.Nodes.Select(n => n.Condition).ToList() is [{ } c1, { } c2]
                && c1.FieldId == c2.FieldId && typeOf(c1.FieldId) == "phone"
                && new[] { c1, c2 }.FirstOrDefault(x => x.Operator == "ne") is { } neq
                && new[] { c1, c2 }.Any(x => x.Operator == "isEmpty")
                && (neq.Value ?? "").Trim().Trim('\'') is { Length: > 0 } nv && PhoneDigits(nv).Length == 0)
            {
                node.Group = null;
                node.Condition = new FilterCondition { FieldId = c1.FieldId, Operator = "isNotEmpty" };
                continue;
            }
            if (node.Group is { } g) { TypedValues(g, typeOf); continue; }
            if (node.Condition is not { } c || c.ValueFieldId is not null || !string.IsNullOrEmpty(c.SubField) || c.Value is null) continue;
            var type = typeOf(c.FieldId);
            var raw = c.Value.Trim().Trim('\'');
            // Live realm: a date / date-time compared with milliseconds since 1970 ({16.OAF.1773568800000}) is that instant.
            if (type is "date" or "timestamp" && raw.Length >= 9 && raw.All(char.IsDigit) && long.TryParse(raw, out var ms))
            {
                var at = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
                c.Value = type == "date" ? at.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                    : at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
                continue;
            }
            // Live realm: an unchecked box and a blank one are the same "0" ({19.EX.0} finds both; {19.XEX.1} too).
            if (type == "checkbox" && ((c.Operator == "eq" && raw is "0" or "false" or "") || (c.Operator == "ne" && raw is "1" or "true")))
            {
                var either = new FilterGroup { Logic = "OR" };
                either.Nodes.Add(new FilterNode { Condition = new FilterCondition { FieldId = c.FieldId, Operator = "eq", Value = c.Operator == "eq" ? c.Value : "0" } });
                either.Nodes.Add(new FilterNode { Condition = new FilterCondition { FieldId = c.FieldId, Operator = "isEmpty" } });
                node.Condition = null;
                node.Group = either;
                continue;
            }
            if (type == "phone" && c.Operator is "eq" or "ne" or "contains" or "notContains" or "startsWith" or "notStartsWith" or "endsWith" or "notEndsWith")
            {
                var digits = PhoneDigits(c.Value);
                // Live realm: a value without digits ('zz') matches nothing (EX/CT/SW/EW), everything (XCT/XSW), or every
                // non-blank phone (XEX, read as the blank value).
                if (digits.Length == 0 && raw.Length > 0 && c.Operator == "ne")
                {
                    node.Condition = new FilterCondition { FieldId = c.FieldId, Operator = "isNotEmpty" };
                    continue;
                }
                if (digits.Length == 0 && raw.Length > 0)
                {
                    var all = c.Operator is "notContains" or "notStartsWith" or "notEndsWith";
                    node.Condition = new FilterCondition { FieldId = QbIds.RECORD_ID_FID, Operator = all ? "isNotEmpty" : "isEmpty" };
                    continue;
                }
                c.Value = digits;
            }
            else if (type == "multitext" && c.Value.Contains(';'))
            {
                var parts = c.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (c.Operator is "eq" or "ne") c.Value = string.Join(",", parts);
                else if (c.Operator is "includes" or "notIncludes" && parts.Length > 1)
                {
                    var all = new FilterGroup { Logic = c.Operator == "includes" ? "AND" : "OR" };
                    foreach (var part in parts)
                        all.Nodes.Add(new FilterNode { Condition = new FilterCondition { FieldId = c.FieldId, Operator = c.Operator, Value = part } });
                    node.Condition = null;
                    node.Group = all;
                }
            }
        }
    }

    private static readonly string[] DAY_FORMATS = { "MM-dd-yyyy", "M-d-yyyy", "MM/dd/yyyy", "M/d/yyyy", "yyyy-MM-dd" };

    /// <summary>
    /// On a Date / Time field (live realm, app in Eastern time): {f.EX.'03-15-2026'} is that day, AF is after it, OBF is up to its
    /// end, BF / OAF start at its beginning — the day running midnight to midnight in the app's zone (a value with a
    /// time of day is UTC). Rewritten to UTC instants so the shared SQL filter compares them as moments.
    /// </summary>
    public static void ZoneTimestamps(FilterGroup group, Func<long, bool> isTimestamp, TimeZoneInfo zone)
    {
        foreach (var node in group.Nodes)
        {
            if (node.Group is { } g) { ZoneTimestamps(g, isTimestamp, zone); continue; }
            if (node.Condition is not { } c || !isTimestamp(c.FieldId) || c.ValueFieldId is not null || !string.IsNullOrEmpty(c.SubField)
                || c.Value is not { Length: > 0 } value || c.Operator is not ("eq" or "ne" or "gt" or "gte" or "lt" or "lte")) continue;
            var text = value.Trim().Trim('\'');
            if (System.DateTime.TryParseExact(text, DAY_FORMATS, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var day))
            {
                var start = Utc(day.Date, zone);
                var end = Utc(day.Date.AddDays(1), zone);
                FilterCondition At(string op, string v) => new() { FieldId = c.FieldId, Operator = op, Value = v };
                switch (c.Operator)
                {
                    case "eq":
                    case "ne":
                        var range = new FilterGroup { Logic = c.Operator == "eq" ? "AND" : "OR" };
                        range.Nodes.Add(new FilterNode { Condition = At(c.Operator == "eq" ? "gte" : "lt", start) });
                        range.Nodes.Add(new FilterNode { Condition = At(c.Operator == "eq" ? "lt" : "gte", end) });
                        node.Condition = null;
                        node.Group = range;
                        break;
                    case "gt": c.Operator = "gte"; c.Value = end; break;
                    case "gte": c.Value = start; break;
                    case "lt": c.Value = start; break;
                    default: c.Operator = "lt"; c.Value = end; break;   // lte: up to the end of the day
                }
            }
            // A value with a time of day ('03-15-2026 10:30') is UTC in a query (live realm), unlike in API_AddRecord: left as is.
        }
    }

    private static string Utc(System.DateTime wall, TimeZoneInfo zone) =>
        System.TimeZoneInfo.ConvertTimeToUtc(System.DateTime.SpecifyKind(wall, System.DateTimeKind.Unspecified), zone)
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <param name="zone">The app's zone: "today", "yesterday" and the relative periods are that zone's dates (UTC when none is given).</param>
    public static FilterGroup Parse(string where, ISet<int> knownFids, TimeZoneInfo? zone = null) => Parse(where, knownFids, null, zone);

    private static FilterGroup ParseCore(string where, ISet<int> knownFids, Func<long, string?>? typeOf, TimeZoneInfo? zone)
    {
        // Relative periods (IR/XIR) are allowed in a Quickbase where; _ask_ prompts are not (no user to ask).
        // Field 0 ("any field") looks at the text-like fields only (a checkbox would read 'zz' as unchecked).
        ISet<int>? anyField = typeOf is null ? null : knownFids.Where(f => typeOf(f) is "text" or "rich-text" or "text-multi-line"
            or "text-multiple-choice" or "multitext" or "email" or "url" or "phone").ToHashSet();
        where = QuickbaseOrder(QuickbaseEscapes(where), knownFids, anyField);
        var result = QblCriteriaTranslator.Translate(where, fid => knownFids.Contains(fid) ? fid.ToString() : null, allowPrompts: false, allowRelativeDates: true);
        if (!result.Succeeded)
            throw QbApiException.BadRequest($"Invalid query '{where}': {result.Problem}");
        // Resolve today / yesterday / IR periods to literal dates exactly like report runs do (existing helper, called not changed).
        var tree = Application.Reports.Queries.RunReport.RunReportQueryHandler.ResolveDateValueModeConditions(Convert(result.Filter!), zone)!;
        EndsWith(tree);
        ModifiedFallsBackToCreated(tree);
        return tree;
    }

    /// <summary>
    /// Date Modified (fid 2) is never empty in Quickbase — a record never changed reads its Date Created. Our column is NULL
    /// until the first change, so a condition on fid 2 also holds when it is empty and Date Created (fid 1) meets it.
    /// </summary>
    public static void ModifiedFallsBackToCreated(FilterGroup group)
    {
        foreach (var node in group.Nodes)
        {
            if (node.Group is { } g) { ModifiedFallsBackToCreated(g); continue; }
            if (node.Condition is not { FieldId: QbIds.DATE_MODIFIED_FID } c || !string.IsNullOrEmpty(c.SubField)) continue;
            if (c.Operator is "isEmpty" or "isNotEmpty") { c.FieldId = QbIds.DATE_CREATED_FID; continue; }
            var created = new FilterCondition
            {
                FieldId = QbIds.DATE_CREATED_FID, Operator = c.Operator, Value = c.Value, ValueMode = c.ValueMode, ValueFieldId = c.ValueFieldId,
            };
            var never = new FilterGroup { Logic = "AND" };
            never.Nodes.Add(new FilterNode { Condition = new FilterCondition { FieldId = QbIds.DATE_MODIFIED_FID, Operator = "isEmpty" } });
            never.Nodes.Add(new FilterNode { Condition = created });
            var either = new FilterGroup { Logic = "OR" };
            either.Nodes.Add(new FilterNode { Condition = c });
            either.Nodes.Add(new FilterNode { Group = never });
            node.Condition = null;
            node.Group = either;
        }
    }

    /// <summary>
    /// Rewrites a Quickbase query so the translator reads it the way Quickbase does (measured on a live realm):
    /// AND / OR are evaluated strictly left to right (no AND-before-OR) and must be upper case; an unquoted value ends at
    /// the first '.' ({11.EX.301.5} compares with 301); IR / XIR understand only today / yesterday / tomorrow — any other
    /// period matches nothing (IR) or everything (XIR).
    /// </summary>
    public static string QuickbaseOrder(string where, ISet<int>? knownFids = null, ISet<int>? anyFieldFids = null)
    {
        var pos = 0;
        var result = Expr(where, ref pos, top: true, knownFids, anyFieldFids);
        SkipWs(where, ref pos);
        if (pos < where.Length) throw QbApiException.BadRequest($"Invalid query '{where}'");
        return result;
    }

    private static string Expr(string s, ref int i, bool top, ISet<int>? known = null, ISet<int>? any = null)
    {
        var acc = Term(s, ref i, known, any);
        while (true)
        {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] == ')') return acc;
            var op = s.Length - i >= 3 && s.Substring(i, 3) == "AND" ? "AND" : s.Length - i >= 2 && s.Substring(i, 2) == "OR" ? "OR" : null;
            if (op is null) throw QbApiException.BadRequest("Invalid query: expected AND or OR"); // lower case and/or is not Quickbase syntax
            i += op.Length;
            var right = Term(s, ref i, known, any);
            acc = $"({acc}){op}({right})";                         // left to right
        }
    }

    private static string Term(string s, ref int i, ISet<int>? known, ISet<int>? any)
    {
        SkipWs(s, ref i);
        if (i >= s.Length) throw QbApiException.BadRequest("Invalid query: missing condition");
        if (s[i] == '(')
        {
            i++;
            var inner = Expr(s, ref i, top: false, known, any);
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != ')') throw QbApiException.BadRequest("Invalid query: missing ')'");
            i++;
            return inner;
        }
        if (s[i] != '{') throw QbApiException.BadRequest("Invalid query: expected '{'");
        var start = ++i;
        var quoted = false;
        while (i < s.Length && (quoted || s[i] != '}'))
        {
            if (s[i] == '\'') { if (quoted && i + 1 < s.Length && s[i + 1] == '\'') { i += 2; continue; } quoted = !quoted; }
            i++;
        }
        if (i >= s.Length) throw QbApiException.BadRequest("Invalid query: condition is not closed with '}'");
        var body = s[start..i];
        i++;
        // Field 0 = any field (live realm: {0.CT.''} = every record, {0.EX.'zz'} = a record where some field is 'zz').
        var d = body.IndexOf('.');
        if (d > 0 && body[..d].Trim().Trim('\'') == "0" && known is not null)
        {
            var rest = body[(d + 1)..];
            var d2 = rest.IndexOf('.');
            if (d2 > 0 && rest[..d2].Trim().Equals("CT", StringComparison.OrdinalIgnoreCase) && rest[(d2 + 1)..].Trim() == "''") return "{" + ALWAYS + "}";
            var parts = (any ?? known).Where(f => f > 0).OrderBy(f => f).Select(f => Condition(f + "." + rest, known) is var x && x.StartsWith('(') ? "(" + x + ")" : "{" + x + "}").ToList();
            return parts.Count == 0 ? "{" + NEVER + "}" : parts.Aggregate((a, b) => $"({a})OR({b})");
        }
        var condition = Condition(body, known);
        return condition.StartsWith('(') ? "(" + condition + ")" : "{" + condition + "}";
    }

    /// <summary>Quickbase's operators (any case). A condition with any other operator holds for every record (live realm:
    /// {6.ZZ.'a'}AND{6.EX.'x'} = {6.EX.'x'}); one on a field the table does not have holds for none.</summary>
    private static readonly HashSet<string> KnownOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "EX", "XEX", "CT", "XCT", "SW", "XSW", "EW", "XEW", "GT", "GTE", "LT", "LTE", "BF", "AF", "OBF", "OAF",
        "HAS", "XHAS", "TV", "XTV", "IR", "XIR",
    };
    private const string ALWAYS = "3.XEX.''", NEVER = "3.EX.''";
    private static readonly AsyncLocal<Func<long, string?>?> _types = new();
    private static readonly AsyncLocal<TimeZoneInfo?> _zone = new();
    private static readonly System.Text.RegularExpressions.Regex LAST_NEXT_DAYS = new(@"^(last|next) (\d+) d$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly string[] IR_DAY_FORMATS = { "yyyy-MM-dd", "MM-dd-yyyy", "M-d-yyyy", "MM/dd/yyyy", "M/d/yyyy" };

    /// <summary>
    /// IR / XIR on a date or Date / Time field (live realm 2026-12-04): "last N d" is the N days before today, "next N d" the N days
    /// after it, a date is that day; any other text matches nothing (IR) / everything (XIR). Null when not one of these.
    /// </summary>
    public static string? Period(string fid, string plain, bool negate, System.DateTime today)
    {
        System.DateTime from, to;
        var m = LAST_NEXT_DAYS.Match(plain);
        if (m.Success)
        {
            var n = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (n <= 0) return null;
            (from, to) = m.Groups[1].Value == "last" ? (today.AddDays(-n), today.AddDays(-1)) : (today.AddDays(1), today.AddDays(n));
        }
        else if (System.DateTime.TryParseExact(plain, IR_DAY_FORMATS, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
            (from, to) = (day.Date, day.Date);
        else return null;
        string D(System.DateTime d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return negate
            ? $"(({{{fid}.BF.'{D(from)}'}})OR({{{fid}.AF.'{D(to)}'}}))OR({{{fid}.EX.''}})"
            : $"({{{fid}.OAF.'{D(from)}'}})AND({{{fid}.OBF.'{D(to)}'}})";
    }   // Record ID# is never blank
    /// <summary>Marks an EW / XEW value sent through the translator as CT / XCT (it has no ends-with); <see cref="EndsWith"/> restores it.</summary>
    private const char ENDS_WITH_MARK = '\u0001';

    private static string Condition(string body, ISet<int>? known = null)
    {
        var d1 = body.IndexOf('.');
        var d2 = d1 < 0 ? -1 : body.IndexOf('.', d1 + 1);
        if (d2 < 0) return body;
        var fid = body[..d1];
        var op = body[(d1 + 1)..d2];
        var value = body[(d2 + 1)..];
        if (!KnownOperators.Contains(op.Trim())) return ALWAYS;
        if (known is not null && int.TryParse(fid.Trim().Trim('\''), out var fidNumber) && !known.Contains(fidNumber)) return NEVER;
        if (!value.StartsWith('\'') && !value.StartsWith("_FID_", StringComparison.OrdinalIgnoreCase) && value.IndexOf('.') is var dot and >= 0)
            value = value[..dot];                                   // unquoted values stop at the first '.'
        if (op.Equals("IR", StringComparison.OrdinalIgnoreCase) || op.Equals("XIR", StringComparison.OrdinalIgnoreCase))
        {
            var plain = value.Trim('\'').Trim().ToLowerInvariant();
            var negate = op.Equals("XIR", StringComparison.OrdinalIgnoreCase);
            if (plain is "today" or "yesterday" or "tomorrow") return $"{fid}.{(negate ? "XEX" : "EX")}.'{plain}'";
            var today = System.TimeZoneInfo.ConvertTimeFromUtc(System.DateTime.UtcNow, _zone.Value ?? System.TimeZoneInfo.Utc).Date;
            if (Period(fid, plain, negate, today) is { } period) return period;
            return negate ? "3.XEX.''" : "3.EX.''";                 // an unknown period: nothing in range
        }
        var bare = value.Trim().Trim('\'');
        var type = int.TryParse(fid.Trim().Trim('\''), out var typedFid) ? _types.Value?.Invoke(typedFid) : null;
        var opName = op.Trim().ToUpperInvariant();
        // Live realm 2026-12-04: EX / XEX compare '_curuser_' as plain text (only TV means "the current user").
        if (opName is "EX" or "XEX" && bare.Equals("_curuser_", StringComparison.OrdinalIgnoreCase) && type is "user" or "multiuser")
            return opName == "EX" ? NEVER : ALWAYS;
        // HAS / XHAS look into a list (multi-select text / users); on any other field HAS matches nothing, XHAS everything.
        if (opName is "HAS" or "XHAS" && type is not null && type is not ("multitext" or "multiuser"))
            return opName == "HAS" ? NEVER : ALWAYS;
        // A checkbox reads true / yes / 1 and false / no / 0; any other value matches nothing (EX) / everything (XEX).
        if (opName is "EX" or "XEX" && type == "checkbox" && bare.Length > 0)
        {
            var flag = bare.ToLowerInvariant() switch { "true" or "yes" or "1" => "1", "false" or "no" or "0" => "0", _ => null };
            if (flag is null) return opName == "EX" ? NEVER : ALWAYS;
            return $"{fid}.{op}.'{flag}'";
        }
        // TV / XTV (true value) on a plain value is EX / XEX, except that a blank value matches nothing (TV) / everything (XTV).
        if (op.Trim() is var o && (o.Equals("TV", StringComparison.OrdinalIgnoreCase) || o.Equals("XTV", StringComparison.OrdinalIgnoreCase))
            && !bare.Equals("_curuser_", StringComparison.OrdinalIgnoreCase))
        {
            var neg = o.Equals("XTV", StringComparison.OrdinalIgnoreCase);
            if (bare.Length == 0) return neg ? ALWAYS : NEVER;
            return $"{fid}.{(neg ? "XEX" : "EX")}.{value}";
        }
        if (op.Trim().Equals("EW", StringComparison.OrdinalIgnoreCase) || op.Trim().Equals("XEW", StringComparison.OrdinalIgnoreCase))
            // Live realm (2026-12-04): XEW is NOT negated — {6.XEW.'son'} returns the same records as {6.EW.'son'}.
            return $"{fid}.CT.'{ENDS_WITH_MARK}{bare}'";
        return $"{fid}.{op}.{value}";
    }

    /// <summary>Turns the marked CT / XCT conditions back into ends-with / does-not-end-with.</summary>
    private static void EndsWith(FilterGroup group)
    {
        foreach (var node in group.Nodes)
        {
            if (node.Group is { } g) { EndsWith(g); continue; }
            if (node.Condition is not { } c || c.Value is null || c.Value.Length == 0 || c.Value[0] != ENDS_WITH_MARK) continue;
            c.Value = c.Value[1..];
            c.Operator = c.Operator == "notContains" ? "notEndsWith" : "endsWith";
        }
    }

    private static void SkipWs(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

    /// <summary>
    /// Quickbase escapes a quote inside a value as <c>\'</c> and a backslash as <c>\\</c> ('O\'Brien'); the translator reads
    /// a doubled quote instead. Rewrites the escapes (only inside quoted values) without touching the translator.
    /// </summary>
    public static string QuickbaseEscapes(string where)
    {
        if (!where.Contains('\\')) return where;
        var sb = new System.Text.StringBuilder(where.Length);
        var inQuote = false;
        for (var i = 0; i < where.Length; i++)
        {
            var c = where[i];
            if (inQuote && c == '\\' && i + 1 < where.Length && where[i + 1] is '\'' or '\\')
            {
                sb.Append(where[i + 1] == '\'' ? "''" : "\\");
                i++;
                continue;
            }
            if (c == '\'')
            {
                // A doubled quote inside a value stays a literal quote.
                if (inQuote && i + 1 < where.Length && where[i + 1] == '\'') { sb.Append("''"); i++; continue; }
                inQuote = !inQuote;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static FilterGroup Convert(PblFilterGroup group)
    {
        var target = new FilterGroup { Logic = string.Equals(group.Logic, "or", StringComparison.OrdinalIgnoreCase) ? "OR" : "AND" };
        foreach (var c in group.Conditions)
        {
            var condition = Convert(c);
            // Quickbase: a blank value "does not contain / start with / equal" anything, so negative operators match blanks.
            // Our SQL filter (NOT LIKE / <>) skips NULLs, so add "OR is empty" here instead of changing the shared filter.
            if ((condition.Value is not null || condition.ValueMode is not null) && condition.Operator is "ne" or "notContains" or "notStartsWith" or "notEndsWith" or "notIncludes")
            {
                var either = new FilterGroup { Logic = "OR" };
                either.Nodes.Add(new FilterNode { Condition = condition });
                either.Nodes.Add(new FilterNode { Condition = new FilterCondition { FieldId = condition.FieldId, Operator = "isEmpty" } });
                target.Nodes.Add(new FilterNode { Group = either });
            }
            else target.Nodes.Add(new FilterNode { Condition = condition });
        }
        foreach (var g in group.Groups)
            target.Nodes.Add(new FilterNode { Group = Convert(g) });
        return target;
    }

    private static FilterCondition Convert(PblFilterCondition c)
    {
        var op = c.Operator;
        var value = c.Value;
        if (c.UseCurrentUser)
        {
            op = op == "ne" ? "isNotCurrentUser" : "isCurrentUser";
            value = null;
        }
        else if (string.IsNullOrEmpty(value) && c.ValueMode is null && op is "eq" or "ne")
        {
            op = op == "eq" ? "isEmpty" : "isNotEmpty";
            value = null;
        }
        return new FilterCondition
        {
            FieldId = long.Parse(c.FieldName),
            Operator = op,
            Value = value,
            // today / yesterday / relative periods / field-to-field (_FID_n) comparisons.
            ValueMode = c.UseCurrentUser ? null : c.ValueMode,
            ValueFieldId = long.TryParse(c.ValueFieldName, out var other) ? other : null,
        };
    }
}
