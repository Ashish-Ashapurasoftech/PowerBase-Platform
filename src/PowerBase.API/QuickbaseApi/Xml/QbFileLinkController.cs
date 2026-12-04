using Microsoft.AspNetCore.Mvc;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.API.QuickbaseApi.V1.Services;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.API.QuickbaseApi.Xml;

/// <summary>
/// Quickbase file link: <c>GET /up/{tableId}/g/r{rid}/e{fid}/v{version}/{fileName}?usertoken=...</c> (the <c>&lt;url&gt;</c> of a
/// file in API_DoQuery fmt=structured). Answers the file bytes as an attachment; failures are Quickbase's small XML body with
/// HTTP 404 (live realm 2026-12-04: errcode 30 for a row it cannot read — also without a token — and 81 for a missing file).
/// </summary>
[Route("up/{tableId}/g/{rid}/{fid}/{version}/{*fileName}")]
public sealed class QbFileLinkController : ControllerBase
{
    private readonly QbFileService _files;
    private readonly IQueryContext _identity;

    public QbFileLinkController(QbFileService files, IQueryContext identity)
    {
        _files = files;
        _identity = identity;
    }

    [HttpGet]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(string), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(string tableId, string rid, string fid, string version, CancellationToken ct)
    {
        const string ROW = "The specified Row doesn't exist or has been deleted";
        var r = rid.StartsWith('r') ? QbFileUrl.Decode(rid[1..]) : null;
        var f = fid.StartsWith('e') ? QbFileUrl.Decode(fid[1..]) : null;
        var v = version.StartsWith('v') ? QbFileUrl.Decode(version[1..]) : null;
        if (r is null or <= 0 || f is null || v is null || _identity.UserId <= 0 || _identity.TenantId <= 0) return Error(30, ROW);
        try
        {
            var (base64, name) = await _files.DownloadAsync(tableId, r.Value.ToString(), f.Value.ToString(), (int)v.Value, ct);
            Response.Headers.ContentDisposition = "attachment; filename*=utf-8''" + Uri.EscapeDataString(name);
            return File(Convert.FromBase64String(base64), QbFileUrl.ContentType(name));
        }
        catch (QbApiException e) when (e.Description == "The file doesn't exist or has been deleted")
        {
            return Error(81, "The file doesn't exist or has been deleted");
        }
        catch (Exception e) when (e is QbApiException or Domain.Exceptions.DomainException or UnauthorizedAccessException)
        {
            return Error(30, ROW);
        }
    }

    private static ContentResult Error(int code, string text) => new()
    {
        StatusCode = 404,
        ContentType = "application/xml; charset=utf-8",
        Content = "<qdbapi xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">"
            + $"<errcode>{code}</errcode><errtext>{text}</errtext></qdbapi>",
    };
}
