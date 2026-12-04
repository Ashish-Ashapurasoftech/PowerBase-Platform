namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Quickbase's XML file link (live realm, 2026-12-04): <c>{realm}/up/{tableId}/g/r{rid}/e{fid}/v{version}/{fileName}</c>, the
/// numbers in Quickbase's base 32 ("abcdefghijkmnpqrstuvwxyz23456789", a = 0; rid 1 = "b", fid 24 = "2", version 0 = "a" =
/// the current file). A GET on it (with <c>?usertoken=</c>) returns the file itself; the file name part is not checked.
/// </summary>
public static class QbFileUrl
{
    private const string DIGITS = "abcdefghijkmnpqrstuvwxyz23456789";

    public static string Encode(long n)
    {
        if (n <= 0) return "a";
        var s = new System.Text.StringBuilder();
        while (n > 0) { s.Insert(0, DIGITS[(int)(n % 32)]); n /= 32; }
        return s.ToString();
    }

    public static long? Decode(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        long n = 0;
        foreach (var c in s)
        {
            var d = DIGITS.IndexOf(c);
            if (d < 0 || n > long.MaxValue / 32) return null;
            n = n * 32 + d;
        }
        return n;
    }

    public static string Up(string tableId, long rid, long fid, string fileName) =>
        $"/up/{tableId}/g/r{Encode(rid)}/e{Encode(fid)}/va/{Uri.EscapeDataString(fileName)}";

    /// <summary>Turns the REST file url "/files/{table}/{rid}/{fid}/{version}" into the XML one.</summary>
    public static string? FromRestUrl(string url, string fileName)
    {
        var p = url.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 5 || p[0] != "files" || !long.TryParse(p[2], out var rid) || !long.TryParse(p[3], out var fid)) return null;
        return Up(p[1], rid, fid, fileName);
    }

    /// <summary>Content type Quickbase answers a file download with (text/plain for .txt, octet-stream for .csv).</summary>
    public static string ContentType(string fileName) =>
        Path.GetExtension(fileName).Equals(".csv", StringComparison.OrdinalIgnoreCase) ? "application/octet-stream" : QbInputValues.ContentType(fileName);
}
