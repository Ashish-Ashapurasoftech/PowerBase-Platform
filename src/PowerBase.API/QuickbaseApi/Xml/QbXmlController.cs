using Microsoft.AspNetCore.Mvc;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.API.QuickbaseApi.Xml;

/// <summary>
/// Quickbase XML API endpoint: <c>POST|GET /db/{dbid}</c> with the action in the <c>QUICKBASE-ACTION</c> header (or <c>?a=</c>).
/// Quickbase answers XML calls with HTTP 200 and reports failures in <c>errcode</c>/<c>errtext</c>; this does the same.
/// </summary>
[Route("db/{dbid}")]
public sealed class QbXmlController : ControllerBase
{
    private readonly QbXmlDispatcher _dispatcher;
    private readonly IQueryContext _identity;
    private readonly ILogger<QbXmlController> _logger;

    public QbXmlController(QbXmlDispatcher dispatcher, IQueryContext identity, ILogger<QbXmlController> logger)
    {
        _dispatcher = dispatcher;
        _identity = identity;
        _logger = logger;
    }

    [HttpPost, HttpGet]
    [Produces("text/xml")]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    public async Task<ContentResult> Handle(string dbid, CancellationToken ct)
    {
        // Live realm 2026-12-04: a dbid that cannot be one (wrong characters / length, upper case) is not routed at all: errcode 102
        // in Quickbase's front-end layout (no XML declaration, two-space indent, <errdetails> with a request id).
        if (!dbid.Equals("main", StringComparison.OrdinalIgnoreCase) && Common.QbIdResolver.CheckShape(dbid, "dbid", table: true) is not null)
            return new ContentResult
            {
                StatusCode = 400, ContentType = "text/xml; charset=utf-8",
                Content = "<qdbapi>\n  <errtext>Invalid request - we cannot understand the URL you specified.</errtext>\n  <errcode>102</errcode>\n"
                    + $"  <errdetails>{Guid.NewGuid()}:unrecognized URI</errdetails>\n</qdbapi>",
            };
        string? body = null;
        if (Request.ContentLength is > 0 || Request.Headers.TransferEncoding.Count > 0)
        {
            if (Request.Body.CanSeek) Request.Body.Position = 0;
            using var reader = new StreamReader(Request.Body, leaveOpen: true);
            body = await reader.ReadToEndAsync(ct);
        }

        QbXmlRequest? req = null;
        string action = Request.Headers[QbXmlRequest.ACTION_HEADER].FirstOrDefault() ?? Request.Query["a"].FirstOrDefault() ?? Request.Query["act"].FirstOrDefault() ?? "";
        try
        {
            req = QbXmlRequest.Parse(dbid, Request.Headers[QbXmlRequest.ACTION_HEADER].FirstOrDefault(), Request.Query, body);
            action = req.Action;
            if (string.IsNullOrWhiteSpace(action))
                throw new QbXmlException(QbXmlErrors.NO_SUCH_OPERATION, "No Such Operation", "This operation does not exist. Please check the URL.");
            if (_identity.UserId <= 0 || _identity.TenantId <= 0)
                throw NoIdentity(req);
            QbXmlResponse response;
            // Quickbase never runs form rules on an API call (live realm 2026-12-08): none of the writes below checks them.
            using (Application.Records.FormRuleBypass.Begin())
                response = await _dispatcher.DispatchAsync(req, ct);
            if (response.Html is { } html)
                return new ContentResult { Content = html, ContentType = "text/html; charset=utf-8", StatusCode = 200 };
            if (response.Raw is { } raw) return Xml(raw, 200);
            return Xml(response.ToXml(req.Udata), 200);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var err = QbXmlErrors.From(ex);
            if (ex is not (QbXmlException or Domain.Exceptions.DomainException or Common.QbApiException or UnauthorizedAccessException))
                _logger.LogError(ex, "Quickbase XML call {Action} on {DbId} failed", action, dbid);
            var errorXml = new QbXmlResponse(action).ToXml(req?.Udata, err.Code, err.Message, err.Detail, err.Extra);
            if (QbXmlQueryActions.UsesCrlf(action)) errorXml = QbXmlQueryActions.ToCrlf(errorXml);
            return Xml(errorXml, err.Status ?? QbXmlErrors.HttpStatus(err.Code));
        }
    }

    /// <summary>
    /// Live realm 2026-12-04: a user token that does not resolve → 83; a ticket → 4 "Bad ticket" (HTTP 401); neither → 24, naming
    /// the app token when one was given (we have no app tokens on this API, so any app token is "not assigned").
    /// </summary>
    private static QbXmlException NoIdentity(QbXmlRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.Get("usertoken")))
            return new QbXmlException(QbXmlErrors.INVALID_USER_TOKEN, "Invalid error code: 83", "User token is invalid"); // Quickbase's own text
        if (!string.IsNullOrWhiteSpace(req.Get("ticket")))
            return new QbXmlException(QbXmlErrors.BAD_TICKET, "Bad ticket", "Your ticket was not formatted correctly.") { Status = 401 };
        var appToken = req.Get("apptoken");
        return new QbXmlException(QbXmlErrors.INVALID_APP_TOKEN, "Invalid Application Token", string.IsNullOrWhiteSpace(appToken)
            ? "An Application Token must be supplied."
            : $"The Application Token {appToken.Trim()} has not been assigned to this Application. To read about assigning an Application Token to your application go to https://help.quickbase.com/user-assistance/app_tokens.html") { Status = 400 };
    }

    private static ContentResult Xml(string xml, int status) => new() { Content = AsciiEntities(xml), ContentType = "text/xml; charset=utf-8", StatusCode = status };

    /// <summary>Quickbase XML writes every non-ASCII character as a decimal character reference (live realm: "Ü" → "&amp;#220;").</summary>
    /// <remarks>
    /// This matches a Unicode (UTF-8) Quickbase app. A legacy Windows-1252 app (e.g. the realm's "Test" app, 2026-12-08) instead stores
    /// unmappable characters as "?" and writes 1252 codes ("“" → "&amp;#147;"); PowerBase keeps full Unicode like a UTF-8 app.
    /// </remarks>
    public static string AsciiEntities(string xml)
    {
        if (xml.All(c => c < 128)) return xml;
        var sb = new System.Text.StringBuilder(xml.Length + 32);
        for (var i = 0; i < xml.Length; i++)
        {
            var c = xml[i];
            if (c < 128) { sb.Append(c); continue; }
            var cp = char.IsHighSurrogate(c) && i + 1 < xml.Length && char.IsLowSurrogate(xml[i + 1]) ? char.ConvertToUtf32(c, xml[++i]) : c;
            sb.Append("&#").Append(cp).Append(';');
        }
        return sb.ToString();
    }
}
