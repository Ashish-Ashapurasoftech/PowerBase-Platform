using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.QbMigration;

/// <summary>One version of a QuickBase file attachment, from the <c>versions</c> of a file field's value.</summary>
public sealed record QbFileVersion(int Number, string FileName, DateTime? UploadedUtc, string? Creator);

/// <summary>A QuickBase file version after its bytes were uploaded to PowerBase (name/path/size/type as the upload returned them).</summary>
public sealed record QbUploadedFileVersion(QbFileVersion Version, string Name, string Path, long Size, string Type);

/// <summary>What the files command does with one record's attachment.</summary>
public enum QbFileDecision
{
    /// <summary>PowerBase has no file in the field: copy every version.</summary>
    Copy,
    /// <summary>PowerBase already has exactly these versions (an earlier files run): nothing to do.</summary>
    AlreadyCopied,
    /// <summary>PowerBase has a different file (changed in PowerBase, or QuickBase changed since): left alone and reported.</summary>
    Conflict,
}

/// <summary>QuickBase file attachments -> PowerBase File values, in the exact shape PowerBase writes itself
/// (FileReservationContract.PreserveReservation): the current file with name/path/size/type/uploadedOn/uploadedBy and its
/// revision keys, older versions oldest first under <c>revisions</c>. Pure functions; the files command does the I/O.</summary>
public static class QbFileValues
{
    /// <summary>The versions in a QuickBase file value (<c>{"url": ..., "versions": [{versionNumber, fileName, uploaded, creator}]}</c>),
    /// oldest first. Empty when the field holds no file.</summary>
    public static IReadOnlyList<QbFileVersion> Versions(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<QbFileVersion>();
        foreach (var v in versions.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Object) continue;
            if (!v.TryGetProperty("versionNumber", out var n) || !n.TryGetInt32(out var number) || number <= 0) continue;
            var name = Text(v, "fileName");
            if (string.IsNullOrWhiteSpace(name)) continue;
            result.Add(new QbFileVersion(number, System.IO.Path.GetFileName(name), Date(Text(v, "uploaded")), Creator(v)));
        }
        return result.OrderBy(v => v.Number).ToList();
    }

    /// <summary>The newest <paramref name="limit"/> versions: PowerBase keeps no more than its field's revision limit (current file included).</summary>
    public static IReadOnlyList<QbFileVersion> Keep(IReadOnlyList<QbFileVersion> versions, int limit) =>
        versions.Count <= limit ? versions : versions.Skip(versions.Count - limit).ToList();

    /// <summary>The field's revision limit, read the way PowerBase reads it (FileRecordWriteService): all revisions = 100, else
    /// RevisionLimit clamped to 1..100, default 3.</summary>
    public static int RevisionLimit(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return 3;
        try
        {
            var settings = JsonSerializer.Deserialize<FileSettings>(settingsJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return settings?.KeepAllRevisions == true ? 100 : Math.Clamp(settings?.RevisionLimit ?? 3, 1, 100);
        }
        catch (JsonException) { return 3; }
    }

    /// <summary>Whether to copy, given the field's current PowerBase value (plain text, decrypted) and the QuickBase versions to keep.
    /// "Already copied" means the same versions in the same order with the same names and upload times, each with a stored file.</summary>
    public static QbFileDecision Decide(string? existing, IReadOnlyList<QbFileVersion> versions)
    {
        if (string.IsNullOrWhiteSpace(existing)) return QbFileDecision.Copy;
        JsonNode? root;
        try { root = JsonNode.Parse(existing); }
        catch (JsonException) { return QbFileDecision.Conflict; }
        if (root is JsonArray array) root = array.OfType<JsonObject>().FirstOrDefault();
        if (root is not JsonObject current) return QbFileDecision.Conflict;

        var stored = new List<JsonObject>();
        if (current["revisions"] is JsonArray revisions) stored.AddRange(revisions.OfType<JsonObject>());
        stored.Add(current);
        if (stored.Count != versions.Count) return QbFileDecision.Conflict;
        for (var i = 0; i < stored.Count; i++)
        {
            var s = stored[i];
            var v = versions[i];
            if (!string.Equals(s["name"]?.ToString(), v.FileName, StringComparison.Ordinal)) return QbFileDecision.Conflict;
            if (string.IsNullOrWhiteSpace(s["path"]?.ToString())) return QbFileDecision.Conflict;
            if (!long.TryParse(s["size"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) || size <= 0) return QbFileDecision.Conflict;
            if (v.UploadedUtc is { } uploaded &&
                (Date(s["uploadedOn"]?.ToString()) is not { } on || Math.Abs((on - uploaded).TotalSeconds) >= 1)) return QbFileDecision.Conflict;
        }
        return QbFileDecision.AlreadyCopied;
    }

    /// <summary>The PowerBase File value for these uploaded versions (oldest first; the last one is current). Revision ids are
    /// given by the caller so that a rerun writes the same value.</summary>
    public static string Build(IReadOnlyList<QbUploadedFileVersion> versions, Func<QbFileVersion, string> revisionId)
    {
        if (versions.Count == 0) throw new ArgumentException("At least one version is needed.", nameof(versions));
        JsonObject Entry(QbUploadedFileVersion u)
        {
            var o = new JsonObject
            {
                ["name"] = u.Name,
                ["path"] = u.Path,
                ["size"] = u.Size,
                ["type"] = u.Type,
            };
            if (u.Version.UploadedUtc is { } on) o["uploadedOn"] = on;
            if (!string.IsNullOrWhiteSpace(u.Version.Creator)) o["uploadedBy"] = u.Version.Creator.Trim();
            o["revisionId"] = revisionId(u.Version);
            o["revisionNumber"] = u.Version.Number;
            return o;
        }

        var history = new JsonArray();
        for (var i = 0; i < versions.Count - 1; i++)
        {
            var revision = Entry(versions[i]);
            // When the next version arrived, as PowerBase stamps a replaced revision.
            if (versions[i + 1].Version.UploadedUtc is { } replaced) revision["replacedOn"] = replaced;
            history.Add(revision);
        }
        var current = Entry(versions[^1]);
        current["revisionSequence"] = versions.Max(v => v.Version.Number);
        if (history.Count > 0) current["revisions"] = history;
        return current.ToJsonString();
    }

    /// <summary>The content type PowerBase's own QuickBase API stores for an uploaded file name (by extension).</summary>
    public static string ContentType(string fileName) =>
        System.IO.Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".tif" or ".tiff" => "image/tiff",
            ".heic" => "image/heic",
            ".txt" or ".log" => "text/plain",
            ".csv" => "text/csv",
            ".htm" or ".html" => "text/html",
            ".xml" => "application/xml",
            ".json" => "application/json",
            ".rtf" => "application/rtf",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".zip" => "application/zip",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            ".msg" => "application/vnd.ms-outlook",
            ".eml" => "message/rfc822",
            _ => "application/octet-stream",
        };

    private static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    /// <summary>The creator's name as PowerBase stores uploadedBy (a person's name), else their user name or email.</summary>
    private static string? Creator(JsonElement version)
    {
        if (!version.TryGetProperty("creator", out var c)) return null;
        if (c.ValueKind == JsonValueKind.String) return c.GetString();
        if (c.ValueKind != JsonValueKind.Object) return null;
        return new[] { Text(c, "name"), Text(c, "userName"), Text(c, "email") }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
    }

    private static DateTime? Date(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? DateTime.SpecifyKind(d.UtcDateTime, DateTimeKind.Utc) : null;
}
