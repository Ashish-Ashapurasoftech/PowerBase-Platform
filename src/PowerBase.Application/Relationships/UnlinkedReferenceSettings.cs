using System.Text.Json;
using System.Text.Json.Nodes;
using PowerBase.Application.Formulas;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.Relationships;

/// <summary>
/// The Reference settings an unlinked reference field had before Change Type gave it a type that doesn't link (spec §8): its dropdown
/// filter, the "(original)" field and the markers of what it was converted from. Kept on the unlinked field under one reserved key,
/// <see cref="PropertyName"/>, beside the new type's own settings, so linking it again (Change Type back, or a formula saved on the
/// field page) brings them back. Settings validators ignore the key (<see cref="Strip"/>), and a field-page save keeps it
/// (<see cref="CarryOver"/>).
/// </summary>
public static class UnlinkedReferenceSettings
{
    public const string PropertyName = "unlinkedReference";

    /// <summary><paramref name="settingsJson"/> (the new type's settings, may be null) with <paramref name="referenceSettingsJson"/>
    /// kept under the reserved key. Null reference settings leave the settings as they are.</summary>
    public static string? Attach(string? settingsJson, string? referenceSettingsJson)
    {
        if (string.IsNullOrWhiteSpace(referenceSettingsJson)) return settingsJson;
        JsonNode? kept;
        try { kept = JsonNode.Parse(referenceSettingsJson); }
        catch (JsonException) { return settingsJson; }
        if (kept is not JsonObject) return settingsJson;

        var root = ParseObject(settingsJson);
        if (root is null) return settingsJson;   // not a JSON object: nothing can be added without breaking it
        foreach (var key in root.Select(p => p.Key).Where(IsReserved).ToList()) root.Remove(key);
        root[PropertyName] = kept;
        return root.ToJsonString();
    }

    /// <summary>The kept Reference settings JSON, or null when there are none.</summary>
    public static string? RawOf(string? settingsJson)
    {
        var root = ParseObject(settingsJson);
        var key = root?.Select(p => p.Key).FirstOrDefault(IsReserved);
        return key is null || root![key] is not JsonObject kept ? null : kept.ToJsonString();
    }

    /// <summary>The kept Reference settings, or null when there are none.</summary>
    public static ReferenceSettings? Read(string? settingsJson) =>
        RawOf(settingsJson) is { } raw ? FormulaTypeMap.ParseReferenceSettings(raw) : null;

    /// <summary><paramref name="settingsJson"/> without the reserved key (what the type's own validator sees). Null when nothing else is
    /// left; unchanged when there is no such key or it isn't a JSON object.</summary>
    public static string? Strip(string? settingsJson)
    {
        var root = ParseObject(settingsJson);
        if (root is null) return settingsJson;
        var keys = root.Select(p => p.Key).Where(IsReserved).ToList();
        if (keys.Count == 0) return settingsJson;
        foreach (var key in keys) root.Remove(key);
        return root.Count == 0 ? null : root.ToJsonString();
    }

    /// <summary><paramref name="toJson"/> with the kept Reference settings of <paramref name="fromJson"/> when it has some and
    /// <paramref name="toJson"/> doesn't: a field-page save or a Change Type that stays unlinked must not drop them.</summary>
    public static string? CarryOver(string? fromJson, string? toJson) =>
        RawOf(fromJson) is { } kept && RawOf(toJson) is null ? Attach(toJson, kept) ?? toJson : toJson;

    private static bool IsReserved(string key) => string.Equals(key, PropertyName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The settings as a JSON object: blank → an empty object; anything that isn't an object → null.</summary>
    private static JsonObject? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }
}
