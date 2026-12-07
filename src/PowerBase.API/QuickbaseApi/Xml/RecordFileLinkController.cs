using Microsoft.AspNetCore.Mvc;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Records;

namespace PowerBase.API.QuickbaseApi.Xml;

/// <summary>
/// The attachment link — <c>URLRoot() &amp; "up/" &amp; Dbid() &amp; "/a/r" &amp; [Record ID#] &amp; "/e26/v0"</c> — answered by the API itself,
/// for programs that download it (an HttpClient runs no JavaScript, so on the frontend site it only ever gets the page).
/// <c>GET {api}/up/{tableId}/a/r{rid}/e{fid}/v{version}?usertoken=pb_ut_…</c>: QbXmlTokenMiddleware turns the
/// <c>usertoken</c> into the sign-in, as for every <c>/up/</c> link; a signed-in Authorization header works too. Answers the
/// file's bytes; anything wrong is a real error status (401 / 403 / 404 / 400) with a short JSON reason — never a 200.
/// v0 is the current file, vN the file's revision N. The browser link on the frontend downloads the same file the same way.
/// </summary>
[ApiController]
[Route("up/{tableId}/a/{rid}/{fid}/{version}")]
public sealed class RecordFileLinkController : ControllerBase
{
    private readonly RecordFileDownloadService _downloads;
    private readonly IQueryContext _identity;

    public RecordFileLinkController(RecordFileDownloadService downloads, IQueryContext identity)
    {
        _downloads = downloads;
        _identity = identity;
    }

    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(string tableId, string rid, string fid, string version, CancellationToken ct)
    {
        if (Parse(tableId, rid, fid, version) is not { } link)
            return Error(StatusCodes.Status404NotFound, "NOT_FOUND", "This is not a file link. It should look like up/{table}/a/r{record}/e{field}/v{version}.");
        // No sign-in (no token, or a wrong / deleted one): say so, before anything reads the workspace.
        if (_identity.UserId <= 0 || _identity.TenantId <= 0)
            return Error(StatusCodes.Status401Unauthorized, "UNAUTHORIZED", "A valid usertoken is required.");

        // Not found / no permission / not a file field come back as the API's usual error statuses (ExceptionHandlingMiddleware).
        var file = await _downloads.OpenAsync(link.TableId, link.RecordId, link.Fid, link.Version, ct);
        // An uploaded file is never a page of PowerBase: no type sniffing, and sandboxed if a browser shows it anyway.
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "sandbox";
        return File(file.Content, "application/octet-stream", file.FileName, enableRangeProcessing: true);
    }

    /// <summary>The link's parts: the table's id (Dbid()), r{Record ID#}, e{field id}, v{version}; null when one is not that shape.</summary>
    public static (Guid TableId, long RecordId, long Fid, int Version)? Parse(string? tableId, string? rid, string? fid, string? version)
    {
        static string? After(string? s, char prefix) =>
            s is { Length: > 1 } && char.ToLowerInvariant(s[0]) == prefix ? s[1..] : null;
        return Guid.TryParse(tableId, out var table)
               && long.TryParse(After(rid, 'r'), System.Globalization.NumberStyles.None, null, out var r) && r > 0
               && long.TryParse(After(fid, 'e'), System.Globalization.NumberStyles.None, null, out var f) && f > 0
               && int.TryParse(After(version, 'v'), System.Globalization.NumberStyles.None, null, out var v)
            ? (table, r, f, v)
            : null;
    }

    private ObjectResult Error(int status, string code, string message) =>
        new(new { error = new { code, message } }) { StatusCode = status };
}
