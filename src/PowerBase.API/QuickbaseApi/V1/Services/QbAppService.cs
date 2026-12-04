using System.Globalization;
using System.Text.Json;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.API.QuickbaseApi.V1.Services;

/// <summary>Quickbase-compatible getApp, getAppEvents and getRelationships (read only).</summary>
public sealed class QbAppService
{
    private readonly IAppRepository _apps;
    private readonly IAppTableRepository _tables;
    private readonly IAppAccessService _access;
    private readonly IAppVariableRepository _variables;
    private readonly IPipelineRepository _pipelines;
    private readonly IUserRepository _users;
    private readonly IRelationshipRepository _relationships;
    private readonly QbSchemaService _schema;
    private readonly IAppFieldRepository _fields;

    public QbAppService(IAppRepository apps, IAppTableRepository tables, IAppAccessService access, IAppVariableRepository variables,
        IPipelineRepository pipelines, IUserRepository users, IRelationshipRepository relationships, QbSchemaService schema, IAppFieldRepository fields)
    {
        _apps = apps;
        _tables = tables;
        _access = access;
        _variables = variables;
        _pipelines = pipelines;
        _users = users;
        _relationships = relationships;
        _schema = schema;
        _fields = fields;
    }

    /// <summary>getApp: GET /v1/apps/{appId}.</summary>
    public async Task<IDictionary<string, object?>> GetAppAsync(Guid appPublicId, CancellationToken ct)
    {
        await _access.RequirePermissionByAppPublicIdAsync(appPublicId, PermissionCodes.TablesRead, ct);
        var app = await _apps.GetByPublicIdAsync(appPublicId, ct);
        var security = ReadSecurity(app.SecurityOptions);
        var result = new Dictionary<string, object?>
        {
            ["created"] = Iso(app.CreatedOn),
            ["dataClassification"] = "None",
            ["dateFormat"] = AppFormattingSettings.GetDateFormatString(app.Formatting),
            ["description"] = app.Description ?? "",
            ["hasEveryoneOnTheInternet"] = false,
            ["id"] = QbIds.Format(app.PublicId),
            ["memoryInfo"] = new Dictionary<string, object?> { ["estMemory"] = 0.0m, ["estMemoryInclDependentApps"] = 0.0m },   // decimal keeps "0.0" as Quickbase writes it
            ["name"] = app.Name,
            ["securityProperties"] = new Dictionary<string, object?>
            {
                ["allowClone"] = security.AllowNonAdminsToCopy,
                ["allowExport"] = security.AllowNonAdminsToExport,
                ["enableAppTokens"] = security.RequireAppTokens,
                ["hideFromPublic"] = security.HideFromPublicSearch,
                ["mustBeRealmApproved"] = security.OnlyApprovedUsersAccess,
                ["useIPFilter"] = security.OnlyApprovedIpAddressesAccess,
            },
            ["timeZone"] = QbTimeZone.QbLabel(app.Formatting),
            ["updated"] = Iso(app.ModifiedOn ?? app.CreatedOn),
        };
        // Quickbase lists "variables" only when the app has some.
        var variables = await _variables.ListAsync(app.Id, ct);
        if (variables.Count > 0)
            result["variables"] = variables.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .Select(v => new Dictionary<string, object?> { ["name"] = v.Name, ["value"] = v.Value }).ToList();
        return result;
    }

    /// <summary>getAppEvents: GET /v1/apps/{appId}/events — the app's PowerFlows (Quickbase "pipeline" events), each on the
    /// table its trigger step watches. PowerFlows without a trigger table are not table events and are left out.</summary>
    public async Task<IReadOnlyList<IDictionary<string, object?>>> GetAppEventsAsync(Guid appPublicId, CancellationToken ct)
    {
        await _access.RequirePermissionByAppPublicIdAsync(appPublicId, PermissionCodes.TablesRead, ct);
        var appId = await _apps.GetIdByPublicIdAsync(appPublicId, ct);
        var owners = new Dictionary<long, IDictionary<string, object?>?>();
        var result = new List<IDictionary<string, object?>>();
        foreach (var pipeline in await _pipelines.ListByAppIdAsync(appId, ct))
        {
            var steps = await _pipelines.GetStepsByPipelineIdAsync(pipeline.Id, ct);
            var trigger = steps.Where(s => !s.IsDeleted && s.ParentStepId is null).OrderBy(s => s.DisplayOrder).FirstOrDefault();
            if (trigger is null || PipelineRecordSource.TableId(trigger.ConfigJson) is not { } tableId) continue;
            if (!owners.TryGetValue(pipeline.CreatedBy, out var owner))
            {
                try
                {
                    var u = await _users.GetByIdAsync(pipeline.CreatedBy, ct);
                    owner = new Dictionary<string, object?> { ["email"] = u.Email, ["id"] = QbIds.Format(u.PublicId), ["name"] = u.Name, ["userName"] = u.Email };
                }
                catch (PowerBase.Domain.Exceptions.NotFoundException) { owner = null; }
                owners[pipeline.CreatedBy] = owner;
            }
            result.Add(new Dictionary<string, object?>
            {
                ["isActive"] = pipeline.IsActive,
                ["name"] = pipeline.Name,
                ["owner"] = owner,
                ["tableId"] = QbIds.Format(Guid.Parse(tableId)),
                ["type"] = "pipeline",
            });
        }
        return result;
    }

    /// <summary>getRelationships: GET /v1/tables/{tableId}/relationships — the relationships where the table is the child
    /// (Quickbase: a parent-only table returns an empty list).</summary>
    public async Task<IDictionary<string, object?>> GetRelationshipsAsync(Guid tablePublicId, int skip, CancellationToken ct)
    {
        await _access.RequirePermissionByTablePublicIdAsync(tablePublicId, PermissionCodes.FieldsRead, ct);
        var child = await _tables.GetByPublicIdAsync(tablePublicId, ct);
        var rels = (await _relationships.ListByChildTableAsync(child.Id, ct)).Where(r => !r.IsDeleted).OrderBy(r => r.ReferenceFid).ToList();
        var childFields = await _schema.GetFieldsAsync(tablePublicId, includeFieldPerms: false, ct);
        var childRaw = await AllFieldsAsync(child.Id, ct);
        var page = rels.Skip(Math.Max(0, skip)).ToList();
        var items = new List<IDictionary<string, object?>>();
        foreach (var rel in page)
        {
            AppTable parent;
            try { parent = await _tables.GetByIdAsync(rel.ParentTableId, ct); }
            catch (PowerBase.Domain.Exceptions.NotFoundException) { continue; }
            var fk = childFields.FirstOrDefault(f => f.Id == rel.ReferenceFid);
            var lookups = childRaw.Where(f => f.TypeCode == "Lookup" && Setting(f.Settings, "ReferenceFid") == rel.ReferenceFid)
                .Select(f => childFields.FirstOrDefault(c => c.Id == f.Fid)).Where(f => f is not null).OrderBy(f => f!.Id)
                .Select(f => (IDictionary<string, object?>)new Dictionary<string, object?> { ["id"] = f!.Id, ["label"] = f.Label, ["type"] = f.FieldType }).ToList();
            var item = new Dictionary<string, object?>
            {
                ["childTableId"] = QbIds.Format(child.PublicId),
                ["foreignKeyField"] = fk is null ? null : new Dictionary<string, object?> { ["id"] = fk.Id, ["label"] = fk.Label, ["type"] = fk.FieldType },
                ["id"] = rel.ReferenceFid,
                ["isCrossApp"] = parent.AppId != child.AppId,
                ["lookupFields"] = lookups,
                ["parentTableId"] = QbIds.Format(parent.PublicId),
            };
            var summaries = await SummariesAsync(parent, child, rel, ct);
            if (summaries.Count > 0) item["summaryFields"] = summaries;
            items.Add(item);
        }
        return new Dictionary<string, object?>
        {
            ["metadata"] = new Dictionary<string, object?> { ["numRelationships"] = items.Count, ["skip"] = Math.Max(0, skip), ["totalRelationships"] = rels.Count },
            ["relationships"] = items,
        };
    }

    private async Task<List<IDictionary<string, object?>>> SummariesAsync(AppTable parent, AppTable child, Relationship rel, CancellationToken ct)
    {
        var list = new List<IDictionary<string, object?>>();
        IReadOnlyList<PowerBase.API.QuickbaseApi.V1.Models.QbFieldResponse> shaped;
        try { shaped = await _schema.GetFieldsAsync(parent.PublicId, includeFieldPerms: false, ct); }
        catch (QbApiException) { return list; }
        foreach (var f in (await AllFieldsAsync(parent.Id, ct)).Where(f => f.TypeCode == "Summary"))
        {
            if (Setting(f.Settings, "ChildTableId") != child.Id) continue;
            if (Setting(f.Settings, "ReferenceFid") is { } r && r != rel.ReferenceFid) continue;
            var s = shaped.FirstOrDefault(x => x.Id == f.Fid);
            if (s is not null) list.Add(new Dictionary<string, object?> { ["id"] = s.Id, ["label"] = s.Label, ["type"] = s.FieldType });
        }
        return list.OrderBy(d => (long)d["id"]!).ToList();
    }

    private async Task<IReadOnlyList<AppField>> AllFieldsAsync(long tableId, CancellationToken ct) => await _fields.ListByTableAsync(tableId, ct);

    private static long? Setting(string? settings, string name)
    {
        if (string.IsNullOrWhiteSpace(settings)) return null;
        try
        {
            using var doc = JsonDocument.Parse(settings);
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var v)) return v;
        }
        catch (JsonException) { }
        return null;
    }

    private static AppSecurityOptionsSettings ReadSecurity(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new AppSecurityOptionsSettings();
        try { return JsonSerializer.Deserialize<AppSecurityOptionsSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); }
        catch (JsonException) { return new AppSecurityOptionsSettings(); }
    }

    private static string Iso(DateTime value) =>
        DateTime.SpecifyKind(value, value.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : value.Kind)
            .ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
