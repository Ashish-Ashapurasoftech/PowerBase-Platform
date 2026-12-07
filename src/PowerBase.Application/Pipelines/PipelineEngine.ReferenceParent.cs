using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Enums;

namespace PowerBase.Application.Pipelines;

/// <summary>
/// A field of the record a Reference points at, read through the Reference: <c>{{steps.ref.fid_R.fid_P}}</c> is field P of the parent
/// record that Reference R of the step's record holds, and <c>{{steps.ref.fid_R.fid_P.email}}</c> one detail of the person when P is a
/// User field. Quickbase relates a table to a User-keyed parent through a User field and reads that person
/// (<c>{{a.related_user_setting.email}}</c>); PowerBase keeps the relation as a Reference to the parent record, and the person is the
/// parent's User field. Only tokens of this shape whose first field is a Reference are handled here; every other token goes the way
/// it always has.
/// </summary>
public partial class PipelineEngine
{
    internal static readonly Regex ReferenceParentTokenRegex = new(
        @"\{\{\s*([^{}]*?\.fid_\d+)\.fid_(\d+)(?:\.(id|name|first_name|last_name|email|screen_name))?\s*\}\}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Per token (<c>{{…fid_R}}</c> plus the parent field id): the parent table and field, once the token was worked out.
    /// Null for a token whose first field is not a Reference.</summary>
    private readonly ConcurrentDictionary<string, (AppTable Table, AppField Field)?> _referenceParentFields = new();

    /// <summary>Parent values read so far: (parent table id, parent row id, parent field id) → the value as a step output holds it.</summary>
    private readonly ConcurrentDictionary<(long Table, long Row, int Fid), JsonElement> _referenceParentValues = new();

    private static string ReferenceParentKey(string referenceToken, int parentFid) => referenceToken + "#" + parentFid.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads, before a step runs, the parent values its <c>{{…fid_R.fid_P}}</c> tokens need, so token evaluation (which is
    /// synchronous) can answer from memory. A parent field the flow's role may not read stays empty.</summary>
    private async Task PrefetchReferenceParentDataAsync(string? configJson, string payloadJson, string? executionPath, List<PipelineStep>? allSteps, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(configJson) || !configJson.Contains(".fid_", StringComparison.OrdinalIgnoreCase)) return;
        // The config is JSON: a token inside a string value may be escaped; the token characters themselves never are.
        var matches = ReferenceParentTokenRegex.Matches(configJson);
        if (matches.Count == 0) return;
        var services = CurrentStepServices;
        var fieldRepo = services.GetService<IAppFieldRepository>() ?? _fieldRepo;
        var tableRepo = services.GetService<IAppTableRepository>() ?? _tableRepo;
        var recordRepo = services.GetService<IRecordRepository>() ?? _recordRepo;
        if (fieldRepo is null || tableRepo is null || recordRepo is null) return;

        var wantedUsers = new HashSet<long>();
        foreach (Match match in matches)
        {
            var referenceToken = "{{" + match.Groups[1].Value + "}}";
            var parentFid = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var key = ReferenceParentKey(referenceToken, parentFid);
            if (!_referenceParentFields.TryGetValue(key, out var parent))
            {
                parent = await ResolveReferenceParentAsync(referenceToken, parentFid, payloadJson, allSteps, fieldRepo, tableRepo, ct);
                _referenceParentFields[key] = parent;
            }
            if (parent is not { } p) continue;

            List<long> rowIds;
            try { rowIds = ParseUserIds(EvaluateTokens(referenceToken, payloadJson, executionPath, allSteps)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { continue; }
            var missing = rowIds.Where(id => !_referenceParentValues.ContainsKey((p.Table.Id, id, parentFid))).Distinct().ToList();
            if (missing.Count > 0)
                await LoadReferenceParentValuesAsync(p.Table, p.Field, missing, fieldRepo, recordRepo, ct);
            if (match.Groups[3].Success && PipelineUserFieldFilter.IsUserField(p.Field))
                foreach (var id in rowIds)
                    if (_referenceParentValues.TryGetValue((p.Table.Id, id, parentFid), out var value))
                        foreach (var userId in ParseUserIds(JsonText(value))) wantedUsers.Add(userId);
        }
        if (wantedUsers.Count > 0)
            await PipelineUserFieldFilter.LoadAsync(services.GetService<IUserRepository>(), wantedUsers, _userTokenInfo, _logger, ct);
    }

    /// <summary>The parent table and field behind <c>{{…fid_R}}</c> + P: null when R is not a Reference, or P is not a field of its
    /// parent table.</summary>
    private async Task<(AppTable Table, AppField Field)?> ResolveReferenceParentAsync(string referenceToken, int parentFid, string payloadJson,
        List<PipelineStep>? allSteps, IAppFieldRepository fieldRepo, IAppTableRepository tableRepo, CancellationToken ct)
    {
        var reference = await CachedTokenSourceFieldAsync(referenceToken, payloadJson, allSteps, fieldRepo, tableRepo, ct);
        if (reference is null) return null;
        try
        {
            if (await ParentTableOfAsync(reference, fieldRepo, ct) is not long parentTableId) return null;
            var table = await tableRepo.GetByIdAsync(parentTableId, ct);
            if (table is null) return null;
            var fields = await fieldRepo.ListByTableAsync(table.Id, ct);
            return fields.FirstOrDefault(f => f.Fid == parentFid) is { } field ? (table, field) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The parent table of Reference {Token} could not be read.", referenceToken);
            return null;
        }
    }

    /// <summary>The parent table of a Reference, or of the Reference a Lookup's value comes from (a Lookup whose result is a
    /// Reference — Quickbase's "Client - Related User Setting" — holds a record of that same parent table). Null for any other field.</summary>
    private static async Task<long?> ParentTableOfAsync(AppField field, IAppFieldRepository fieldRepo, CancellationToken ct)
    {
        for (var hop = 0; hop < 6; hop++)
        {
            if (field.TypeCode == nameof(FieldTypeCode.Reference))
                return FormulaTypeMap.ParseReferenceSettings(field.Settings)?.ParentTableId;
            if (field.TypeCode != "Lookup") return null;
            var lookup = FormulaTypeMap.ParseLookupSettings(field.Settings);
            if (lookup is null || !string.Equals(lookup.ResultTypeCode ?? lookup.SourceTypeCode, nameof(FieldTypeCode.Reference), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(lookup.SourceTypeCode, "Lookup", StringComparison.OrdinalIgnoreCase)) return null;
            if (lookup.SourceTableId is not long sourceTable || lookup.SourceFid is not int sourceFid) return null;
            var source = (await fieldRepo.ListByTableAsync(sourceTable, ct)).FirstOrDefault(f => f.Fid == sourceFid);
            if (source is null) return null;
            field = source;
        }
        return null;
    }

    private async Task LoadReferenceParentValuesAsync(AppTable table, AppField field, IReadOnlyList<long> rowIds,
        IAppFieldRepository fieldRepo, IRecordRepository recordRepo, CancellationToken ct)
    {
        var fid = field.Fid!.Value;
        // The flow's role decides what it may read of the parent, as when a step reads that table itself.
        var access = await GetRestrictedAccessAsync(table, ct);
        var readable = ReadableFieldIds(access);
        var allowed = readable is null || readable.Contains(fid);

        var empty = JsonDocument.Parse("null").RootElement.Clone();
        if (!allowed)
        {
            foreach (var id in rowIds) _referenceParentValues[(table.Id, id, fid)] = empty;
            return;
        }

        var computed = PhysicalNaming.IsComputedTypeCode(field.TypeCode);
        var fields = computed ? await fieldRepo.ListByTableAsync(table.Id, ct) : new List<AppField> { field };
        var rows = await recordRepo.GetRowsByIdsAsync(table, computed ? fields.ToList() : [field], rowIds, ct);
        var ordered = rowIds.Where(rows.ContainsKey).ToList();
        IReadOnlyList<IReadOnlyDictionary<long, object?>>? computedValues = null;
        if (computed && ordered.Count > 0)
            computedValues = await ProjectComputedAsync(table, fields.ToList(), ordered.Select(id => rows[id]).ToList(), ct);

        foreach (var id in rowIds)
        {
            object? value = null;
            var index = ordered.IndexOf(id);
            if (index >= 0)
            {
                if (computed)
                    value = computedValues is not null && computedValues[index].TryGetValue(fid, out var c) ? c : null;
                else if (rows[id].TryGetValue(PhysicalNaming.GetPhysicalColumnName(field), out var stored))
                    value = StoredFieldValue(rows[id], field, stored);
            }
            _referenceParentValues[(table.Id, id, fid)] = JsonSerializer.SerializeToElement(value);
        }
    }

    /// <summary>Swaps each <c>{{…fid_R.fid_P}}</c> token for field P of the parent record(s), and <c>{{…fid_R.fid_P.email}}</c> for that
    /// detail of the person P holds: empty when the Reference is blank. A token whose first field is not a Reference (or that was
    /// not read ahead) is left as written.</summary>
    private string ExpandReferenceParentTokens(string input, string payloadJson, string? executionPath, List<PipelineStep>? allSteps)
        => ReferenceParentTokenRegex.Replace(input, match =>
        {
            var referenceToken = "{{" + match.Groups[1].Value + "}}";
            var parentFid = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (!_referenceParentFields.TryGetValue(ReferenceParentKey(referenceToken, parentFid), out var parent) || parent is not { } p)
                return match.Value;
            string raw;
            try { raw = EvaluateTokens(referenceToken, payloadJson, executionPath, allSteps); }
            catch (Exception) { return match.Value; }
            var rowIds = ParseUserIds(raw);
            if (rowIds.Count == 0) return string.Empty;
            var detail = match.Groups[3].Success ? match.Groups[3].Value.ToLowerInvariant() : null;
            var values = new List<string>();
            foreach (var id in rowIds)
            {
                if (!_referenceParentValues.TryGetValue((p.Table.Id, id, parentFid), out var value)) return match.Value;
                var text = JsonText(value);
                if (detail is null || !PipelineUserFieldFilter.IsUserField(p.Field)) { values.Add(text); continue; }
                foreach (var userId in ParseUserIds(text))
                    values.Add(detail == "id"
                        ? userId.ToString(CultureInfo.InvariantCulture)
                        : _userTokenInfo.TryGetValue(userId, out var info) ? PipelineUserFieldFilter.DetailOf(userId, info, detail) : string.Empty);
            }
            return string.Join(", ", values.Where(v => v.Length > 0));
        });

    /// <summary>A parent value as a token reads it, the way the same value reads from a step's own output.</summary>
    private string JsonText(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return string.Empty;
        var payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["steps"] = new Dictionary<string, object> { ["__parent"] = new Dictionary<string, JsonElement> { ["v"] = value } } });
        return EvaluateTokens("{{steps.__parent.v}}", payload);
    }

    /// <summary>The type a condition compares a <c>{{…fid_R.fid_P}}</c> token as: the parent field's (a person's id a number, any other
    /// detail text). Null when the token is not one, or was not read ahead.</summary>
    private (string Category, AppField? Field)? ReferenceParentCategory(string token)
    {
        var trimmed = token.Trim();
        if (ReferenceParentTokenRegex.Match(trimmed) is not { Success: true } match || match.Length != trimmed.Length) return null;
        var key = ReferenceParentKey("{{" + match.Groups[1].Value + "}}", int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
        if (!_referenceParentFields.TryGetValue(key, out var parent) || parent is not { } p) return null;
        if (match.Groups[3].Success)
            return (match.Groups[3].Value.Equals("id", StringComparison.OrdinalIgnoreCase) ? "NUMBER" : "TEXT", null);
        return (PipelineFilterEvaluator.GetTypeCategory(p.Field), p.Field);
    }
}
