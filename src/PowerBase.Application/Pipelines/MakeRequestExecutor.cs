using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using PowerBase.Domain.Exceptions;
using YamlDotNet.Serialization;

namespace PowerBase.Application.Pipelines;

public sealed class MakeRequestExecutor
{
    public const int MaxBytes = 10 * 1024 * 1024;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
    public MakeRequestExecutor(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => _send = send;

    /// <summary>Quickbase HTTP channel, Errors = automatic: a 5xx or 429 response is retried up to 10 times with a back-off
    /// ("Got a transient error from remote system. Retrying operation (n/10) with a back-off."), then the step fails.</summary>
    public const int TransientRetries = 10;
    public Func<int, TimeSpan> RetryDelay { get; set; } = attempt => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt)));
    private static InvalidOperationException Invalid(string message) => new(message);
    private static readonly HashSet<string> ForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase) { "Transfer-Encoding", "Content-Encoding", "Content-Length", "Host" };

    /// <summary>A Quickbase API address that reaches a PowerBase request at run time (built from a record value or formula, e.g.
    /// <c>https://realm.quickbase.com/db/{dbid}?a=API_EditRecord&amp;usertoken=…</c>): the same path on PowerBase's
    /// Quickbase-compatible API, which finds tables and apps by their Quickbase ids. Quickbase credentials are dropped — the
    /// PowerBase account signs the call.</summary>
    private static Uri QuickbaseToCompatible(Uri quickbase)
    {
        var kept = quickbase.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.Split('=')[0] is var key && !key.Equals("usertoken", StringComparison.OrdinalIgnoreCase)
                        && !key.Equals("apptoken", StringComparison.OrdinalIgnoreCase) && !key.Equals("ticket", StringComparison.OrdinalIgnoreCase));
        var query = string.Join("&", kept);
        return new Uri(new Uri("https://powerbase.internal/"), quickbase.AbsolutePath.TrimStart('/') + (query.Length > 0 ? "?" + query : ""));
    }

    public static Uri BuildUrl(MakeRequestDefinition config, Func<string?, string> resolve)
    {
        if (config.IsPowerBase)
        {
            var value = resolve(config.Url);
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("//") || value.Contains('\\')) throw Invalid("A valid PowerBase URL is required.");
            if (Uri.TryCreate(value, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
                return PowerBase.Application.Import.Qbl.QuickbaseApiUrlMap.IsQuickbaseApi(absolute) ? QuickbaseToCompatible(absolute) : absolute;
            return new Uri(new Uri("https://powerbase.internal/"), value.TrimStart('/'));
        }
        if (config.IsWebhooks)
        {
            // Quickbase's Webhooks channel: one full URL, sent as written (no account, no base URL).
            var value = resolve(config.Url).Trim();
            if (!Uri.TryCreate(value, UriKind.Absolute, out var webhookUri) || webhookUri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(webhookUri.UserInfo))
                throw Invalid("URL must be an HTTP or HTTPS URL without embedded credentials.");
            return webhookUri;
        }
        var baseValue = resolve(string.IsNullOrWhiteSpace(config.BaseUrl) ? config.Url : config.BaseUrl);
        if (!Uri.TryCreate(baseValue, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(baseUri.UserInfo))
            throw Invalid("Base URL must be an HTTP or HTTPS URL without embedded credentials.");
        var path = resolve(config.Path);
        Uri target;
        if (string.IsNullOrWhiteSpace(path)) target = baseUri;
        else if (Uri.TryCreate(path, UriKind.Absolute, out var full) && full.Scheme is "http" or "https") target = full;
        else
        {
            if (path.StartsWith("//") || path.Contains('\\')) throw Invalid("Path must stay within the connection base URL.");
            var prefix = new UriBuilder(baseUri) { Query = "", Fragment = "", Path = baseUri.AbsolutePath.TrimEnd('/') + "/" }.Uri;
            target = new Uri(prefix, path.TrimStart('/'));
        }
        if (target.Scheme != baseUri.Scheme || target.Authority != baseUri.Authority || !target.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.Ordinal))
            throw Invalid("Request URL must stay within the connection base URL.");
        var query = ParseQuery(baseUri.Query);
        foreach (var pair in ParseQuery(target.Query)) query[pair.Key] = pair.Value;
        foreach (var group in config.QueryParams.Where(x => !string.IsNullOrWhiteSpace(x.HeaderName)).GroupBy(x => resolve(x.HeaderName)))
            query[group.Key] = group.Select(x => resolve(x.Value)).ToList();
        if (config.AuthType == "API Key" && config.ApiKeyPlacement.Contains("Query", StringComparison.OrdinalIgnoreCase))
        {
            var key = resolve(config.ApiKeyName);
            if (string.IsNullOrWhiteSpace(key)) throw Invalid("API key name is required.");
            if (ParseQuery(target.Query).ContainsKey(key) || config.QueryParams.Any(x => resolve(x.HeaderName) == key))
                throw Invalid("The API key query parameter cannot be overridden.");
            query[key] = new() { resolve(config.ApiKeyValue) };
        }
        return new UriBuilder(target) { Query = string.Join("&", query.SelectMany(pair => pair.Value.Select(value => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(value)))), Fragment = "" }.Uri;
    }
    private static Dictionary<string, List<string>> ParseQuery(string query)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            var key = WebUtility.UrlDecode(pair[0]);
            if (!result.TryGetValue(key, out var values)) result[key] = values = new();
            values.Add(pair.Length > 1 ? WebUtility.UrlDecode(pair[1]) : "");
        }
        return result;
    }
    public async Task<MakeRequestResult> ExecuteAsync(MakeRequestDefinition config, Func<string?, string> resolve, CancellationToken ct, Action<Dictionary<string, object?>>? audit = null)
    {
        config.Validate();
        var method = resolve(config.Method).ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(method)) method = "GET";
        if (!new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" }.Contains(method)) throw Invalid("Unsupported HTTP method.");
        using var request = new HttpRequestMessage(new HttpMethod(method), BuildUrl(config, resolve));
        var contentType = string.IsNullOrWhiteSpace(config.ContentType) ? "" : resolve(config.ContentType).Trim();
        if (contentType.Contains('\r') || contentType.Contains('\n')) throw Invalid("Invalid content type.");
        if (config.IsWebhooks)
        {
            // Quickbase's Webhooks channel sends the body as written (any method) and the Content type exactly as given — no
            // charset added; without one, no Content-Type header at all.
            var text = resolve(config.Body);
            if (method != "HEAD" && (text.Length > 0 || contentType.Length > 0))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                if (bytes.Length > MaxBytes) throw Invalid("Request content exceeds 10 MB.");
                request.Content = new ByteArrayContent(bytes);
                if (contentType.Length > 0) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
        }
        else if (new[] { "POST", "PUT", "PATCH", "DELETE" }.Contains(method))
        {
            var encoding = ResolveEncoding(config.Encoding);
            var bytes = encoding.GetBytes(resolve(config.Body));
            if (bytes.Length > MaxBytes) throw Invalid("Request content exceeds 10 MB.");
            request.Content = new ByteArrayContent(bytes);
            if (config.IsPowerBase)
            {
                // PowerBase's own API reads JSON unless the step says otherwise.
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType.Length == 0 ? "application/json" : contentType);
                request.Content.Headers.ContentType.CharSet = encoding.WebName;
            }
            // Quickbase's HTTP channel has no Content type: the body goes without a Content-Type header unless the
            // connection or the step headers name one (an older imported step may still carry one: it is sent as written).
            else if (contentType.Length > 0) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        var connectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddHeader(string name, string value)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (ForbiddenHeaders.Contains(name) || name.Any(c => c <= 32 || c >= 127) || value.Contains('\r') || value.Contains('\n'))
                throw Invalid("Invalid or reserved HTTP header: " + name);
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                request.Content ??= new ByteArrayContent(Array.Empty<byte>());
                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) { request.Content.Headers.Remove("Content-Type"); request.Content.Headers.TryAddWithoutValidation("Content-Type", value); }
                else if (!request.Content.Headers.TryAddWithoutValidation(name, value)) throw Invalid("Invalid HTTP header: " + name);
            }
        }
        foreach (var header in config.ConnectionHeaders)
        {
            var name = resolve(header.HeaderName);
            if (string.IsNullOrWhiteSpace(name)) continue;
            AddHeader(name, resolve(header.Value)); connectionNames.Add(name);
        }
        foreach (var header in config.IsPowerBase || config.IsWebhooks ? config.HeadersList : config.StepHeaders.Count > 0 ? config.StepHeaders : config.HeadersList)
        {
            var names = resolve(header.HeaderName).Replace("\r\n", "\n").Split('\n');
            var values = resolve(header.Value).Replace("\r\n", "\n").Split('\n');
            if (names.Length != values.Length) throw Invalid("Header name and value lists must contain the same number of lines.");
            for (var i = 0; i < names.Length; i++)
            {
                if (connectionNames.Contains(names[i])) continue;
                AddHeader(names[i], values[i]);
            }
        }
        if (config.IsWebhooks) await AuthenticateWebhookAsync(config, request, resolve, ct);
        else if (!config.IsPowerBase) await AuthenticateAsync(config, request, resolve, ct);
        object? BodyValue(string value)
        {
            try { return JsonSerializer.Deserialize<JsonElement>(value); }
            catch (JsonException) { return value; }
        }
        Dictionary<string, string> AuditHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers) =>
            headers.ToDictionary(x => x.Key, x =>
                x.Key.Equals(config.ApiKeyName, StringComparison.OrdinalIgnoreCase) && config.AuthType == "API Key"
                    || x.Key.Contains("authorization", StringComparison.OrdinalIgnoreCase)
                    || x.Key.Contains("cookie", StringComparison.OrdinalIgnoreCase)
                    ? "[REDACTED]" : string.Join(", ", x.Value), StringComparer.OrdinalIgnoreCase);
        var query = ParseQuery(request.RequestUri!.Query);
        if (config.AuthType == "API Key" && !string.IsNullOrEmpty(config.ApiKeyName) && query.ContainsKey(config.ApiKeyName))
            query[config.ApiKeyName] = new() { "[REDACTED]" };
        var requestBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        // What the step sent, for later steps' URL Parameters / Body Parameters (the API key stays redacted).
        var urlParams = RequestParameters.Collapse(query);
        var bodyParams = RequestParameters.FromBody(request.Content?.Headers.ContentType?.MediaType, requestBody);
        var auditData = new Dictionary<string, object?>
        {
            ["RequestMode"] = config.RequestMode ?? "http", ["Method"] = method,
            ["Url"] = request.RequestUri.GetLeftPart(UriPartial.Path), ["QueryParameters"] = query,
            ["Headers"] = AuditHeaders(request.Headers.Concat(request.Content?.Headers.AsEnumerable() ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())),
            ["Body"] = requestBody == null ? null : BodyValue(requestBody)
        };
        audit?.Invoke(auditData);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var retryTransient = config.RequestMode == "http" && (config.ErrorsOption ?? "automatic") == "automatic";
        var retries = 0;
        var pending = retryTransient ? await CloneAsync(request, ct) : null;
        var response = await _send(request, timeout.Token);
        while (retryTransient && retries < TransientRetries && ((int)response.StatusCode >= 500 || (int)response.StatusCode == 429))
        {
            retries++;
            response.Dispose();
            await Task.Delay(RetryDelay(retries), ct);
            var next = await CloneAsync(pending!, ct);
            response = await _send(pending!, timeout.Token);
            pending = next;
        }
        // HTTP Digest (Webhooks channel): the server's 401 challenge is answered once, with the same request.
        if (config.IsWebhooks && config.Authentication == "http-digest" && response.StatusCode == HttpStatusCode.Unauthorized
            && response.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase)) is { } challenge)
        {
            var retry = await CloneAsync(request, ct);
            retry.Headers.Authorization = new("Digest", DigestAuthorization(challenge.Parameter ?? "", method, retry.RequestUri!, resolve(config.Username), resolve(config.Password)));
            response.Dispose();
            response = await _send(retry, timeout.Token);
        }
        using var responseScope = response;
        watch.Stop();
        auditData["HTTPStatus"] = (int)response.StatusCode;
        auditData["StatusMessage"] = response.ReasonPhrase ?? "";
        auditData["ResponseHeaders"] = AuditHeaders(response.Headers.Concat(response.Content.Headers));
        auditData["ResponseBodyAvailable"] = false;
        audit?.Invoke(auditData);
        if (response.Content.Headers.ContentLength > MaxBytes) throw Invalid("Response content exceeds 10 MB.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token)) != 0)
        {
            if (output.Length + read > MaxBytes) throw Invalid("Response content exceeds 10 MB.");
            output.Write(buffer, 0, read);
        }
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
        Encoding responseEncoding;
        try { responseEncoding = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset); }
        catch (ArgumentException) { responseEncoding = Encoding.UTF8; }
        var body = responseEncoding.GetString(output.ToArray());
        auditData["ResponseBody"] = BodyValue(body);
        auditData["ResponseSize"] = output.Length;
        auditData["ResponseBodyAvailable"] = true;
        audit?.Invoke(auditData);
        var status = (int)response.StatusCode;
        // Quickbase's Webhooks channel never fails on the response status (verified: 404 and 500 complete the step with
        // _metadata.status); the Quickbase channel fails on an error status, the HTTP channel follows its Errors option.
        var exempt = config.IsWebhooks || config.ErrorsOption == "none" || config.ErrorsOption == "custom" && (config.ExemptErrorStatuses ?? "").Split(',').Any(x => x.Trim() == status.ToString());
        if (status >= 400 && !exempt)
        {
            // Quickbase's own wording: Quickbase channel "Quickbase reported an error: <message>; <description>" from the API's
            // error body; HTTP channel "Remote service reported an error: HTTP status code 404 for URL <url>", and after the
            // transient retries "Remote service still reports an error after several retries: ...".
            var reported = config.IsPowerBase ? ReportedError(body) : null;
            var target = request.RequestUri?.ToString() ?? "";
            var failure = reported != null ? $"PowerBase reported an error: {reported}"
                : retries > 0 ? $"Remote service still reports an error after several retries: HTTP status code {status} for URL {target}"
                : $"Remote service reported an error: HTTP status code {status} for URL {target}";
            if (status < 500 && status != 429) throw new PipelineRequestRejectedException(status, failure);
            if (retryTransient) throw new PipelineRemoteServiceException(status, failure);
            throw new HttpRequestException(failure, null, response.StatusCode);
        }
        var responseMedia = response.Content.Headers.ContentType?.MediaType ?? "";
        string result = body;
        string? json = null;
        if (config.IsWebhooks || config.IsPowerBase && config.ExpectedPayloadType == null)
        {
            // Quickbase's Webhooks and Quickbase channels: the output is the JSON of the response (an XML response, as the
            // Quickbase XML API returns, becomes the same object Quickbase gives: attributes as "@name", text values as
            // strings); anything else is its text. No payload validation.
            json = ResponseJson(body, responseMedia);
            result = json ?? JsonSerializer.Serialize(body);
            if (body.Length == 0 || method == "HEAD" || status == 204) result = "null";
        }
        else
        {
            var payloadType = config.ExpectedPayloadType ?? (config.RequestMode == "http" || config.IsPowerBase && responseMedia.Contains("json", StringComparison.OrdinalIgnoreCase) ? "JSON" : "TEXT");
            if (!string.IsNullOrEmpty(body) && method != "HEAD" && status != 204)
            {
                try
                {
                    if (payloadType == "JSON") { using var parsed = JsonDocument.Parse(body); result = parsed.RootElement.GetRawText(); }
                    else if (payloadType == "YAML") result = JsonSerializer.Serialize(new DeserializerBuilder().Build().Deserialize<object>(body));
                    else if (payloadType == "XML") System.Xml.Linq.XDocument.Parse(body);
                }
                catch (Exception ex) when (ex is JsonException or YamlDotNet.Core.YamlException or System.Xml.XmlException)
                {
                    if (config.ValidateResponsePayload != "No") throw new PipelineNonRetryableException("Response does not match the expected payload format.");
                    result = JsonSerializer.Serialize(body);
                }
            }
            if (payloadType is "TEXT" or "Raw" or "XML") result = JsonSerializer.Serialize(body);
            if (string.IsNullOrEmpty(result)) result = "null";
            if (payloadType is "JSON" or "YAML" && result != "null" && !result.StartsWith('"')) json = result;
        }
        var reqHeaders = auditData != null && auditData.TryGetValue("Headers", out var hObj) && hObj is Dictionary<string, string> h ? h : new Dictionary<string, string>();
        return new(result, status, response.ReasonPhrase ?? "", response.Headers.Concat(response.Content.Headers).Where(x => !x.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) && !x.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)).ToDictionary(x => x.Key, x => string.Join(", ", x.Value), StringComparer.OrdinalIgnoreCase),
            request.RequestUri?.ToString() ?? "", reqHeaders, urlParams, bodyParams)
        { Body = body, Elapsed = Math.Round(watch.Elapsed.TotalSeconds, 6), Json = json };
    }

    /// <summary>"message; description" of an API error body ({message, description} or {error: {message}}); null otherwise.</summary>
    public static string? ReportedError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) root = error;
            var parts = new[] { "message", "description" }
                .Select(n => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .Where(x => !string.IsNullOrEmpty(x)).ToArray();
            return parts.Length == 0 ? null : string.Join("; ", parts);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The JSON a response carries: JSON as is, XML as Quickbase converts it (xmltodict: an element with attributes or
    /// children is an object, attributes are "@name", repeated elements a list, text "#text" beside attributes, every value a
    /// string), YAML-free. Null when the body is neither.</summary>
    public static string? ResponseJson(string body, string? mediaType)
    {
        var text = body.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.Length == 0) return null;
        if (text[0] is '{' or '[' || (mediaType ?? "").Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            try { using var parsed = JsonDocument.Parse(body); return parsed.RootElement.GetRawText(); }
            catch (JsonException) { }
        }
        if (text[0] == '<')
        {
            try
            {
                var document = System.Xml.Linq.XDocument.Parse(body);
                if (document.Root == null) return null;
                var root = new JsonObject { [document.Root.Name.LocalName] = XmlNode(document.Root) };
                return root.ToJsonString();
            }
            catch (System.Xml.XmlException) { }
        }
        return null;
    }

    private static JsonNode? XmlNode(System.Xml.Linq.XElement element)
    {
        var attributes = element.Attributes().Where(a => !a.IsNamespaceDeclaration).ToList();
        var children = element.Elements().ToList();
        if (attributes.Count == 0 && children.Count == 0)
            return element.IsEmpty || element.Value.Length == 0 ? null : JsonValue.Create(element.Value);
        var node = new JsonObject();
        foreach (var attribute in attributes) node["@" + attribute.Name.LocalName] = attribute.Value;
        foreach (var group in children.GroupBy(c => c.Name.LocalName))
        {
            var items = group.ToList();
            if (items.Count == 1) node[group.Key] = XmlNode(items[0]);
            else node[group.Key] = new JsonArray(items.Select(XmlNode).ToArray());
        }
        var ownText = string.Concat(element.Nodes().OfType<System.Xml.Linq.XText>().Select(t => t.Value)).Trim();
        if (ownText.Length > 0) node["#text"] = ownText;
        return node;
    }

    /// <summary>Quickbase's request encodings are Python codec names (utf_8, latin_1, cp1252…).</summary>
    public static Encoding ResolveEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new UTF8Encoding(false);
        var key = name.Trim().ToLowerInvariant().Replace('_', '-');
        key = key switch { "utf8" or "utf-8" or "u8" => "utf-8", "latin-1" or "latin1" or "l1" or "iso8859-1" => "iso-8859-1", "ascii" or "us-ascii" => "us-ascii", _ => key };
        if (key == "utf-8") return new UTF8Encoding(false);
        if (Regex.IsMatch(key, @"^cp\d+$"))
            return TryEncoding("windows-" + key[2..]) ?? TryEncoding("ibm" + key[2..]) ?? TryEncoding(key[2..]) ?? throw Invalid("Unsupported encoding: " + name);
        return TryEncoding(key) ?? throw Invalid("Unsupported encoding: " + name);
    }
    private static Encoding? TryEncoding(string name)
    {
        try { return Encoding.GetEncoding(name); } catch (ArgumentException) { return null; }
    }
    static MakeRequestExecutor() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static async Task<HttpRequestMessage> CloneAsync(HttpRequestMessage source, CancellationToken ct)
    {
        var copy = new HttpRequestMessage(source.Method, source.RequestUri);
        foreach (var header in source.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (source.Content != null)
        {
            copy.Content = new ByteArrayContent(await source.Content.ReadAsByteArrayAsync(ct));
            foreach (var header in source.Content.Headers) copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return copy;
    }

    /// <summary>RFC 7616 Digest answer (MD5 / SHA-256, qop=auth or none).</summary>
    public static string DigestAuthorization(string challenge, string method, Uri uri, string username, string password, string? cnonce = null)
    {
        var values = Regex.Matches(challenge, @"(\w+)=(?:""([^""]*)""|([^,\s]*))").ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Success && m.Groups[2].Length > 0 || m.Groups[3].Length == 0 ? m.Groups[2].Value : m.Groups[3].Value);
        var realm = values.GetValueOrDefault("realm", ""); var nonce = values.GetValueOrDefault("nonce", "");
        var algorithm = values.GetValueOrDefault("algorithm", "MD5");
        var qop = values.GetValueOrDefault("qop", "").Split(',').Select(q => q.Trim()).FirstOrDefault(q => q == "auth");
        string Hash(string value) => Convert.ToHexString(algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase)
            ? SHA256.HashData(Encoding.UTF8.GetBytes(value)) : MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        cnonce ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var path = uri.PathAndQuery;
        var ha1 = Hash($"{username}:{realm}:{password}");
        if (algorithm.EndsWith("-sess", StringComparison.OrdinalIgnoreCase)) ha1 = Hash($"{ha1}:{nonce}:{cnonce}");
        var ha2 = Hash($"{method}:{path}");
        const string nc = "00000001";
        var answer = qop == null ? Hash($"{ha1}:{nonce}:{ha2}") : Hash($"{ha1}:{nonce}:{nc}:{cnonce}:{qop}:{ha2}");
        var header = $"username=\"{username}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{path}\", algorithm={algorithm}, response=\"{answer}\"";
        if (qop != null) header += $", qop={qop}, nc={nc}, cnonce=\"{cnonce}\"";
        if (values.TryGetValue("opaque", out var opaque)) header += $", opaque=\"{opaque}\"";
        return header;
    }

    /// <summary>Quickbase's Webhooks channel authentication. HTTP Basic sends the username and password even when blank —
    /// Quickbase sends "None" for a blank one (seen: "None:None"). HTTP Digest answers the server's challenge (see the send).
    /// OAuth 2.0 Client Credentials fetches a token from the Token URL, the client id / secret in the Username / Password
    /// fields, placed in the Authorization header, the body or both.</summary>
    private async Task AuthenticateWebhookAsync(MakeRequestDefinition config, HttpRequestMessage request, Func<string?, string> resolve, CancellationToken ct)
    {
        string OrNone(string? value) { var text = resolve(value); return string.IsNullOrEmpty(text) ? "None" : text; }
        switch (config.Authentication)
        {
            case null or "": return;
            case "http-basic":
                request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(OrNone(config.Username) + ":" + OrNone(config.Password))));
                return;
            case "http-digest": return;
            case "oauth2-client":
            {
                var tokenUrl = resolve(config.TokenUrl).Trim();
                if (!Uri.TryCreate(tokenUrl, UriKind.Absolute, out var tokenUri) || tokenUri.Scheme is not ("http" or "https"))
                    throw Invalid("Token URL is required for OAuth 2.0 authentication.");
                var placement = string.IsNullOrWhiteSpace(config.OAuthCredentialsPlacement) ? "both" : config.OAuthCredentialsPlacement.Trim().ToLowerInvariant();
                var clientId = resolve(config.Username); var secret = resolve(config.Password);
                using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, tokenUri);
                var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
                if (placement is "body" or "both") { form["client_id"] = clientId; form["client_secret"] = secret; }
                if (placement is "header" or "both") tokenRequest.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(clientId) + ":" + Uri.EscapeDataString(secret))));
                tokenRequest.Content = new FormUrlEncodedContent(form);
                using var tokenResponse = await _send(tokenRequest, ct);
                if (!tokenResponse.IsSuccessStatusCode) throw Invalid("OAuth token exchange failed.");
                using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));
                if (!tokenJson.RootElement.TryGetProperty("access_token", out var token) || token.ValueKind != JsonValueKind.String) throw Invalid("OAuth token response has no access_token.");
                request.Headers.Authorization = new("Bearer", token.GetString());
                return;
            }
            default: throw Invalid("Unsupported authentication: " + config.Authentication);
        }
    }
    private async Task AuthenticateAsync(MakeRequestDefinition config, HttpRequestMessage request, Func<string?, string> resolve, CancellationToken ct)
    {
        string Required(string? value, string label) { var result = resolve(value); return string.IsNullOrWhiteSpace(result) ? throw Invalid(label + " is required.") : result; }
        switch (config.AuthType)
        {
            case "No Authentication": case "": return;
            case "Basic Authentication": request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Required(config.Username, "Username") + ":" + resolve(config.Password)))); break;
            case "Bearer Token": request.Headers.Authorization = new("Bearer", Required(config.BearerToken, "Bearer token")); break;
            case "API Key":
                if (!config.ApiKeyPlacement.Contains("Query", StringComparison.OrdinalIgnoreCase)) request.Headers.Add(Required(config.ApiKeyName, "API key name"), Required(config.ApiKeyValue, "API key value"));
                break;
            case "JWT": request.Headers.Authorization = new("Bearer", CreateJwt(config, resolve)); break;
            case "OAuth 2.0":
                if (config.OAuthGrantType != "Client credentials")
                {
                    if (string.IsNullOrWhiteSpace(config.OAuthAccessToken)) throw Invalid("Connect this OAuth account before running its authorization-code request.");
                    request.Headers.Authorization = new("Bearer", config.OAuthAccessToken); break;
                }
                using (var tokenRequest = new HttpRequestMessage(HttpMethod.Post, Required(config.OAuthTokenEndpoint, "OAuth token endpoint")))
                {
                    var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
                    if (!string.IsNullOrWhiteSpace(config.OAuthScope)) form["scope"] = resolve(config.OAuthScope);
                    if (config.OAuthClientAuth?.Contains("body", StringComparison.OrdinalIgnoreCase) == true)
                    { form["client_id"] = Required(config.OAuthClientId, "Client ID"); form["client_secret"] = resolve(config.OAuthClientSecret); }
                    else tokenRequest.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Required(config.OAuthClientId, "Client ID") + ":" + resolve(config.OAuthClientSecret))));
                    tokenRequest.Content = new FormUrlEncodedContent(form);
                    using var tokenResponse = await _send(tokenRequest, ct);
                    if (!tokenResponse.IsSuccessStatusCode) throw Invalid("OAuth token exchange failed.");
                    using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));
                    request.Headers.Authorization = new("Bearer", tokenJson.RootElement.GetProperty("access_token").GetString());
                }
                break;
            default: throw Invalid("Unsupported authentication type: " + config.AuthType);
        }
    }
    public static string CreateJwt(MakeRequestDefinition config, Func<string?, string> resolve)
    {
        static string Base64(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var algorithm = string.IsNullOrWhiteSpace(config.JwtAlg) ? "none" : config.JwtAlg.Split(' ')[0];
        var headers = JsonNode.Parse(resolve(config.JwtHeaders)) as JsonObject ?? throw Invalid("JWT headers must be a JSON object.");
        var claims = JsonNode.Parse(resolve(config.JwtClaims)) as JsonObject ?? throw Invalid("JWT claims must be a JSON object.");
        headers["alg"] = algorithm; headers["typ"] = "JWT";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (config.JwtUseIat) claims["iat"] = now;
        var duration = resolve(config.JwtExp);
        double seconds;
        if (!double.TryParse(duration, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out seconds))
        {
            if (!Regex.IsMatch(duration, @"^(\d+[dhms])+$")) throw Invalid("Invalid JWT expiration duration.");
            seconds = Regex.Matches(duration, @"(\d+)([dhms])").Sum(match => double.Parse(match.Groups[1].Value) * (match.Groups[2].Value switch { "d" => 86400, "h" => 3600, "m" => 60, _ => 1 }));
        }
        if (seconds > 0) claims["exp"] = now + (long)seconds;
        var data = Base64(Encoding.UTF8.GetBytes(headers.ToJsonString())) + "." + Base64(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var bytes = Encoding.UTF8.GetBytes(data);
        byte[] signature;
        var key = resolve(config.JwtSigningKey);
        if (algorithm != "none" && string.IsNullOrWhiteSpace(key)) throw Invalid("JWT signing key is required.");
        if (algorithm == "none") signature = Array.Empty<byte>();
        else if (algorithm.StartsWith("HS"))
        {
            using HMAC hmac = algorithm switch { "HS256" => new HMACSHA256(Encoding.UTF8.GetBytes(key)), "HS384" => new HMACSHA384(Encoding.UTF8.GetBytes(key)), "HS512" => new HMACSHA512(Encoding.UTF8.GetBytes(key)), _ => throw Invalid("Unsupported signing algorithm.") };
            signature = hmac.ComputeHash(bytes);
        }
        else if (algorithm is "RS256" or "RS384" or "RS512")
        {
            using var rsa = RSA.Create(); rsa.ImportFromPem(key);
            signature = rsa.SignData(bytes, algorithm == "RS256" ? HashAlgorithmName.SHA256 : algorithm == "RS384" ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1);
        }
        else throw Invalid("Unsupported signing algorithm.");
        return data + "." + Base64(signature);
    }
}
public sealed record MakeRequestResult(string OutputJson, int StatusCode, string StatusMessage, Dictionary<string, string> ResponseHeaders, string RequestUrl, Dictionary<string, string> RequestHeaders,
    Dictionary<string, object?>? RequestUrlParams = null, Dictionary<string, object?>? RequestBodyParams = null)
{
    /// <summary>The response text as received.</summary>
    public string Body { get; init; } = "";
    /// <summary>Seconds the request took (Quickbase's "Elapsed").</summary>
    public double Elapsed { get; init; }
    /// <summary>The response as JSON (Quickbase's "JSON"), or null when it is not JSON / XML.</summary>
    public string? Json { get; init; }
}
