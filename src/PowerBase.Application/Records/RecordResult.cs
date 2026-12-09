using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Records;

public class RecordResult
{
    public Guid Id { get; init; }
    public DateTime CreatedOn { get; init; }
    public DateTime? ModifiedOn { get; init; }
    /// <summary>Internal userId (long) of the user who created this record. Used by the UI for OwnRecords scope gating.</summary>
    public long CreatedBy { get; init; }
    public string? CreatedByName { get; init; }
    public Dictionary<string, object?> Fields { get; init; } = new();

    // userPublicIds: when supplied, User/MultiUser fields resolve to this userPublicId Guid instead
    // of the display name userNames would otherwise produce — see
    // RunReportQueryHandler.ResolveUserPublicIdsAsync's doc comment for why (only
    // GetRecordQueryHandler, backing the Add/Edit Record form's picker, needs this; every other
    // caller leaves it null and keeps getting names). CreatedBy/ModifiedBy are unaffected either
    // way — they always resolve via userNames.
    public static RecordResult FromRow(
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, string>? userNames = null,
        IReadOnlyDictionary<long, object?>? computedValues = null,
        IReadOnlyDictionary<long, Guid>? userPublicIds = null,
        IReadOnlyList<AppField>? tableFields = null)
    {
        var fieldData = new Dictionary<string, object?>();
        AppField? ReferenceFieldOf(int fid) =>
            tableFields?.FirstOrDefault(f => f.Fid == fid) ?? fields.FirstOrDefault(f => f.Fid == fid);
        foreach (var field in fields)
        {
            // Formula fields have no physical column — take the projected value.
            if (PhysicalNaming.IsComputedTypeCode(field.TypeCode))
            {
                var cfid = (field.Fid ?? field.Id).ToString();
                var computed = computedValues != null && field.Fid.HasValue
                    && computedValues.TryGetValue(field.Fid.Value, out var cv) ? cv : null;
                // A Formula_User evaluates to a bare user id and a Formula_ListUser to a list of
                // them — show the name(s), like a stored User/MultiUser field. A Lookup of a parent
                // User-typed field pulls down that same raw id (or list), so it resolves the same way.
                var userTypeCode = field.TypeCode == "Lookup" ? UserLookupSourceType(field) : field.TypeCode;
                fieldData[cfid] = userNames == null ? computed : userTypeCode switch
                {
                    "User" or "MultiUser" or "Formula_User" => ResolveUserValue(computed, userNames),
                    "Formula_ListUser" => ResolveUserIdList(computed, userNames),
                    _ => computed,
                };
                // A Lookup links to the record its Reference points at: the Record ID# its reference column holds (see
                // the Reference case below), when that column was read with the row.
                // An unlinked reference (its field is now Text, Number, ...) holds plain data, not a parent row Id: no link. A reference
                // missing from both `tableFields` (the table's full list, which callers that read a subset pass) and `fields` is taken as linked.
                if (field.TypeCode == "Lookup" && SummaryLookupSources.Settings(field)?.ReferenceFid is int lookupRefFid
                    && !(ReferenceFieldOf(lookupRefFid) is { } lookupRefField && !ReferenceLinkState.IsLinked(lookupRefField))
                    && row.TryGetValue(PhysicalNaming.ColumnName(lookupRefFid), out var lookupRefVal) && lookupRefVal is not null
                    && long.TryParse(lookupRefVal.ToString(), out var lookupParentRid))
                    fieldData[$"{cfid}__rid"] = lookupParentRid;
                continue;
            }

            var col = field.IsSystem && !string.IsNullOrEmpty(field.PhysicalColumnName)
                ? field.PhysicalColumnName
                : PhysicalNaming.ColumnName(field.Fid!.Value);

            if (PhysicalNaming.IsRangeTypeCode(field.TypeCode))
            {
                var endCol = PhysicalNaming.EndColumnName(field.Fid!.Value);
                var startVal = row.TryGetValue(col, out var sv) ? sv : null;
                var endVal   = row.TryGetValue(endCol, out var ev) ? ev : null;
                fieldData[(field.Fid ?? field.Id).ToString()] = new Dictionary<string, object?>
                    { ["start"] = startVal, ["end"] = endVal };
            }
            else if (row.TryGetValue(col, out var val))
            {
                // Resolve internal user IDs to display names for User/MultiUser and system user
                // fields — or, when userPublicIds is supplied (GetRecordQueryHandler only), to the
                // picker-matching Guid instead for User/MultiUser (see the doc comment above).
                var fid = (field.Fid ?? field.Id).ToString();
                if (field.TypeCode is "User" or "MultiUser" && userPublicIds != null)
                {
                    fieldData[fid] = ResolveUserPublicId(val, userPublicIds);
                }
                else if (field.TypeCode is "User" or "MultiUser" && userNames != null)
                {
                    fieldData[fid] = ResolveUserValue(val, userNames);
                }
                else if (userNames != null && field.IsSystem &&
                         field.PhysicalColumnName is "CreatedBy" or "ModifiedBy" &&
                         val is not null && long.TryParse(val.ToString(), out var uid))
                {
                    fieldData[fid] = userNames.TryGetValue(uid, out var name) ? name : val;
                }
                else
                {
                    if (computedValues != null && field.Fid.HasValue && computedValues.TryGetValue(field.Fid.Value, out var cv) && cv != null)
                    {
                        fieldData[fid] = cv;
                    }
                    else
                    {
                        fieldData[fid] = val;
                    }
                }

                // A Reference's column always holds the parent's Record ID#, but the value shown can be its display key
                // text ("ACME-01"). "{fid}__rid" keeps the Record ID#, so a field set to "Display as a link to the parent
                // record" can be a real link (/rid/{id}/view) the browser can hover, copy and open in a new tab.
                if (field.TypeCode == "Reference" && val is not null && long.TryParse(val.ToString(), out var parentRid))
                    fieldData[$"{fid}__rid"] = parentRid;
            }
        }

        if (row.TryGetValue("Id", out var idVal) && idVal is not null)
        {
            fieldData["3"] = idVal;
        }

        var createdBy = row.TryGetValue("CreatedBy", out var cb) && cb is not null ? Convert.ToInt64(cb) : 0L;

        // Forward synthetic ActionButton formula label/color keys.
        // These are stored in computedValues with negative long keys:
        //   -(fid*2+1) = resolved ButtonLabel for the ActionButton field with that fid
        //   -(fid*2+2) = resolved ButtonColor for the ActionButton field with that fid
        // The frontend reads these as "{fid}__label" / "{fid}__color" from the record's fields.
        if (computedValues is not null)
        {
            foreach (var kv in computedValues)
            {
                if (kv.Key >= 0) continue; // positive keys are regular formula fields already handled
                // Decode: negative key → (fid, slot)
                // -(fid*2+1) ⟹ fid = (-key-1)/2, slot=label
                // -(fid*2+2) ⟹ fid = (-key-2)/2, slot=color
                var negKey = -kv.Key;
                if ((negKey - 1) % 2 == 0)
                    fieldData[$"{(negKey - 1) / 2}__label"] = kv.Value;
                else if ((negKey - 2) % 2 == 0)
                    fieldData[$"{(negKey - 2) / 2}__color"] = kv.Value;
            }
        }

        return new RecordResult
        {
            Id = (Guid)row["PublicId"]!,
            CreatedOn = row.TryGetValue("CreatedOn", out var co) && co is DateTime coDate ? coDate : default,
            ModifiedOn = row.TryGetValue("ModifiedOn", out var mo) && mo is DateTime moDate ? moDate : null,
            CreatedBy = createdBy,
            CreatedByName = userNames != null && userNames.TryGetValue(createdBy, out var creatorName) ? creatorName : null,
            Fields = fieldData,
        };
    }

    /// <summary>For a Lookup field whose parent source is User-typed, that source type ("User",
    /// "MultiUser", "Formula_User" or "Formula_ListUser" — captured in LookupSettings.SourceTypeCode,
    /// already resolved through any lookup chain); null for every other field. The looked-up value
    /// is the parent's raw user id(s), so it needs the same id → name resolution.</summary>
    internal static string? UserLookupSourceType(AppField field)
    {
        var sourceType = SummaryLookupSources.Settings(field)?.SourceTypeCode;
        return sourceType is "User" or "MultiUser" or "Formula_User" or "Formula_ListUser" ? sourceType : null;
    }

    private static object? ResolveUserValue(object? val, IReadOnlyDictionary<long, string> userNames)
    {
        if (val is null) return null;
        // MultiUser stored as JSON array of IDs
        var str = val.ToString()!;
        if (str.TrimStart().StartsWith('['))
        {
            try
            {
                var ids = System.Text.Json.JsonSerializer.Deserialize<List<long>>(str);
                if (ids != null)
                    return ids.Select(id => userNames.TryGetValue(id, out var n) ? n : id.ToString()).ToList();
            }
            catch { }
        }
        // Single user — stored as long or GUID string; try long first
        if (long.TryParse(str, out var uid))
            return userNames.TryGetValue(uid, out var name) ? name : val;
        return val;
    }

    /// <summary>Resolves a Formula_ListUser's evaluated list of user ids to display names
    /// (an id with no known name is kept as-is).</summary>
    private static object? ResolveUserIdList(object? val, IReadOnlyDictionary<long, string> userNames)
    {
        if (val is null or string || val is not System.Collections.IEnumerable items) return val;
        var names = new List<string>();
        foreach (var item in items)
        {
            var s = item?.ToString();
            if (string.IsNullOrEmpty(s)) continue;
            names.Add(long.TryParse(s, out var id) && userNames.TryGetValue(id, out var name) ? name : s);
        }
        return names;
    }

    /// <summary>Mirrors <see cref="ResolveUserValue"/>, but resolves to the userPublicId Guid
    /// (as its string form, matching what the Add/Edit Record form's picker options are keyed by
    /// — see AppUserPickerResponse.userPublicId) instead of a display name.</summary>
    private static object? ResolveUserPublicId(object? val, IReadOnlyDictionary<long, Guid> userPublicIds)
    {
        if (val is null) return null;
        var str = val.ToString()!;
        if (str.TrimStart().StartsWith('['))
        {
            try
            {
                var ids = System.Text.Json.JsonSerializer.Deserialize<List<long>>(str);
                if (ids != null)
                    return ids.Select(id => userPublicIds.TryGetValue(id, out var pid) ? pid.ToString() : id.ToString()).ToList();
            }
            catch { }
        }
        if (long.TryParse(str, out var uid))
            return userPublicIds.TryGetValue(uid, out var pid2) ? pid2.ToString() : val;
        return val;
    }
}
