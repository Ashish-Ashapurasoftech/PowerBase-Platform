using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>Make Request behaviour checked against real Quickbase runs (2026-12-08, httpbin echo): the HTTP channel sends no
/// Content-Type; the Webhooks channel sends its Content type exactly; HTTP Basic with blank credentials sends "None:None";
/// the Quickbase channel turns an XML response into JSON ("@id" attributes, string values).</summary>
public class MakeRequestQuickbaseParityTests
{
    private static string Resolve(string? value) => value ?? "";

    private sealed record Sent(HttpMethod Method, Uri Uri, string? ContentType, string Body, Dictionary<string, string> Headers);

    private static (MakeRequestExecutor Executor, List<Sent> Sent) Capture(int status = 200, string body = "{}", string mediaType = "application/json",
        Func<HttpRequestMessage, HttpResponseMessage?>? custom = null)
    {
        var sent = new List<Sent>();
        var executor = new MakeRequestExecutor(async (request, ct) =>
        {
            var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            sent.Add(new(request.Method, request.RequestUri!, request.Content?.Headers.TryGetValues("Content-Type", out var ct2) == true ? string.Join(", ", ct2) : null, text, headers));
            if (custom?.Invoke(request) is { } response) return response;
            var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        });
        return (executor, sent);
    }

    private static MakeRequestDefinition Http(string method = "POST") => new() { RequestMode = "http", BaseUrl = "https://httpbin.org", Path = "/anything/http", Method = method, ExpectedPayloadType = "JSON" };
    private static MakeRequestDefinition Webhook(string method = "POST") => new() { RequestMode = "webhooks", Url = "https://httpbin.org/anything/webhooks", Method = method };

    // ------------------------------------------------------------------ HTTP channel

    [Theory]
    [InlineData("POST")] [InlineData("PUT")] [InlineData("PATCH")] [InlineData("DELETE")]
    public async Task Http_BodyMethods_SendTheBodyWithoutAContentType(string method)
    {
        var c = Http(method); c.Body = "RecordID=1&Amount=10.5&Name=Cares Inc";
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Null(sent.Single().ContentType);
        Assert.Equal(c.Body, sent.Single().Body);
        Assert.Equal(method, sent.Single().Method.Method);
    }

    [Theory]
    [InlineData("GET")] [InlineData("HEAD")] [InlineData("OPTIONS")]
    public async Task Http_NonBodyMethods_SendNoBody(string method)
    {
        var c = Http(method); c.Body = "ignored";
        var (executor, sent) = Capture(body: method == "HEAD" ? "" : "{}");
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("", sent.Single().Body);
        Assert.Null(sent.Single().ContentType);
    }

    [Fact]
    public async Task Http_ContentTypeStepHeader_IsSentExactly()
    {
        var c = Http(); c.Body = "<a/>"; c.StepHeaders.Add(new() { Key = "Content-Type", Value = "application/xml" });
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("application/xml", sent.Single().ContentType);
    }

    [Fact]
    public async Task Http_ImportedContentType_IsSentWithoutACharset()
    {
        var c = Http(); c.Body = "a=1"; c.ContentType = "application/x-www-form-urlencoded";
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("application/x-www-form-urlencoded", sent.Single().ContentType);
    }

    [Theory]
    [InlineData("utf_8", "é", new byte[] { 0xC3, 0xA9 })]
    [InlineData("latin_1", "é", new byte[] { 0xE9 })]
    [InlineData("cp1252", "€", new byte[] { 0x80 })]
    [InlineData("ascii", "a", new byte[] { 0x61 })]
    public void Http_QuickbaseEncodingNames_AreUnderstood(string name, string text, byte[] expected)
        => Assert.Equal(expected, MakeRequestExecutor.ResolveEncoding(name).GetBytes(text));

    [Fact]
    public void Http_UnknownEncoding_IsRejected()
        => Assert.Throws<InvalidOperationException>(() => MakeRequestExecutor.ResolveEncoding("no-such-codec"));

    [Theory]
    [InlineData("JSON", "{\"a\":1}", "{\"a\":1}")]
    [InlineData("TEXT", "plain", "\"plain\"")]
    [InlineData("YAML", "a: 1", "{\"a\":\"1\"}")]
    public async Task Http_ExpectedPayloadTypes(string type, string body, string expected)
    {
        var c = Http("GET"); c.ExpectedPayloadType = type;
        var (executor, _) = Capture(body: body, mediaType: "text/plain");
        var result = await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal(expected, result.OutputJson);
    }

    [Fact]
    public async Task Http_InvalidJson_FailsUnlessValidationIsOff()
    {
        var c = Http("GET");
        await Assert.ThrowsAsync<PipelineNonRetryableException>(() => Capture(body: "<x/>").Executor.ExecuteAsync(c, Resolve, default));
        c.ValidateResponsePayload = "No";
        var result = await Capture(body: "<x/>").Executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("<x/>", JsonSerializer.Deserialize<string>(result.OutputJson!));
    }

    [Theory]
    [InlineData("automatic", 404, true)]
    [InlineData("custom", 404, false)]
    [InlineData("custom", 409, true)]
    [InlineData("none", 500, false)]
    public async Task Http_ErrorsOptions(string option, int status, bool throws)
    {
        var c = Http("GET"); c.ErrorsOption = option; c.ExemptErrorStatuses = "404"; c.ValidateResponsePayload = "No";
        var run = () => Capture(status: status, body: "{}").Executor.ExecuteAsync(c, Resolve, default);
        if (throws) await Assert.ThrowsAnyAsync<Exception>(run);
        else Assert.Equal(status, (await run()).StatusCode);
    }

    // Verified in Quickbase 2026-12-09 (HTTP channel, httpbin): automatic + 404 fails at once with "Remote service reported an
    // error: HTTP status code 404 for URL https://httpbin.org/status/404"; none + 404 (empty body, validate Yes) succeeds with
    // status_code 404; automatic + 500 retries "(1/10) with a back-off", then "Remote service still reports an error after
    // several retries: ...".
    [Fact]
    public async Task Http_Automatic404_FailsOnceWithTheQuickbaseMessage()
    {
        var c = Http(); c.Path = "/status/404";
        var (executor, sent) = Capture(status: 404, body: "");
        var ex = await Assert.ThrowsAsync<PipelineRequestRejectedException>(() => executor.ExecuteAsync(c, Resolve, default));
        Assert.Equal("Remote service reported an error: HTTP status code 404 for URL https://httpbin.org/status/404", ex.Message);
        Assert.Single(sent);
    }

    [Fact]
    public async Task Http_None404_EmptyBody_CompletesWithTheStatus()
    {
        var c = Http(); c.Path = "/status/404"; c.ErrorsOption = "none";
        var result = await Capture(status: 404, body: "").Executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal(404, result.StatusCode);
    }

    [Fact]
    public async Task Http_Automatic500_RetriesTenTimesThenFailsWithTheQuickbaseMessage()
    {
        var c = Http(); c.Path = "/status/500"; c.Body = "a=1";
        var (executor, sent) = Capture(status: 500, body: "");
        executor.RetryDelay = _ => TimeSpan.Zero;
        var ex = await Assert.ThrowsAsync<PipelineRemoteServiceException>(() => executor.ExecuteAsync(c, Resolve, default));
        Assert.Equal("Remote service still reports an error after several retries: HTTP status code 500 for URL https://httpbin.org/status/500", ex.Message);
        Assert.Equal(1 + MakeRequestExecutor.TransientRetries, sent.Count);
        Assert.All(sent, x => Assert.Equal("a=1", x.Body));
        Assert.True(PipelineEngine.IsCatchablePipelineStepError(ex));
    }

    [Fact]
    public async Task Http_Automatic503ThenOk_RetriesUntilSuccess()
    {
        var c = Http(); var calls = 0;
        var (executor, sent) = Capture(custom: _ => ++calls < 3 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") } : null);
        executor.RetryDelay = _ => TimeSpan.Zero;
        Assert.Equal(200, (await executor.ExecuteAsync(c, Resolve, default)).StatusCode);
        Assert.Equal(3, sent.Count);
    }

    [Theory]
    [InlineData("none")] [InlineData("custom")]
    public async Task Http_NonAutomatic500_IsNotRetried(string option)
    {
        var c = Http(); c.ErrorsOption = option; c.ExemptErrorStatuses = "500"; c.ValidateResponsePayload = "No";
        var (executor, sent) = Capture(status: 500, body: "");
        executor.RetryDelay = _ => TimeSpan.Zero;
        Assert.Equal(500, (await executor.ExecuteAsync(c, Resolve, default)).StatusCode);
        Assert.Single(sent);
    }

    [Fact]
    public async Task PowerBase_ErrorBody_FailsWithTheReportedMessage()
    {
        var c = new MakeRequestDefinition { RequestMode = "quickbase", Connection = Guid.NewGuid().ToString(), Url = "https://api.example.test/v1/fields?tableId=bad", Method = "GET" };
        var ex = await Assert.ThrowsAsync<PipelineRequestRejectedException>(() =>
            Capture(status: 404, body: "{\"message\":\"No such database\",\"description\":\"We can't find it\"}").Executor.ExecuteAsync(c, Resolve, default));
        Assert.Equal("PowerBase reported an error: No such database; We can't find it", ex.Message);
    }

    // ------------------------------------------------------------------ Webhooks channel

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/xml")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("text/plain; charset=iso-8859-1")]
    public async Task Webhooks_ContentType_IsSentExactlyAsGiven(string contentType)
    {
        var c = Webhook(); c.ContentType = contentType; c.Body = "RecordID=1&Amount=10.5";
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal(contentType, sent.Single().ContentType);
        Assert.Equal("RecordID=1&Amount=10.5", sent.Single().Body);
    }

    [Fact]
    public async Task Webhooks_NoContentType_SendsNone()
    {
        var c = Webhook(); c.Body = "x";
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Null(sent.Single().ContentType);
    }

    [Theory]
    [InlineData("GET")] [InlineData("POST")] [InlineData("PUT")] [InlineData("PATCH")] [InlineData("DELETE")] [InlineData("OPTIONS")]
    public async Task Webhooks_EveryMethod_SendsItsBody(string method)
    {
        var c = Webhook(method); c.Body = "payload"; c.ContentType = "text/plain";
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal(method, sent.Single().Method.Method);
        Assert.Equal("payload", sent.Single().Body);
    }

    [Fact]
    public async Task Webhooks_Head_SendsNoBody()
    {
        var c = Webhook("HEAD"); c.Body = "payload";
        var (executor, sent) = Capture(body: "");
        var result = await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("", sent.Single().Body);
        Assert.Equal("null", result.OutputJson);
    }

    [Fact]
    public async Task Webhooks_UrlIsUsedAsWritten_WithItsQuery()
    {
        var c = Webhook("GET"); c.Url = "https://httpbin.org/anything/x?a=1&b=two";
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("https://httpbin.org/anything/x?a=1&b=two", sent.Single().Uri.ToString());
    }

    [Theory]
    [InlineData("ftp://example.com/x")]
    [InlineData("/relative/path")]
    [InlineData("https://user:pw@example.com/")]
    [InlineData("")]
    public async Task Webhooks_InvalidUrl_IsRejected(string url)
    {
        var c = Webhook(); c.Url = url;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture().Executor.ExecuteAsync(c, Resolve, default));
    }

    [Fact]
    public async Task Webhooks_Headers_NewlineListsMakeSeveralHeaders()
    {
        var c = Webhook(); c.HeadersList.Add(new() { Name = "X-One\nX-Two", Value = "one\ntwo" });
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("one", sent.Single().Headers["X-One"]);
        Assert.Equal("two", sent.Single().Headers["X-Two"]);
    }

    [Fact]
    public async Task Webhooks_ContentTypeHeader_OverridesTheContentTypeField()
    {
        var c = Webhook(); c.ContentType = "application/json"; c.Body = "{}";
        c.HeadersList.Add(new() { Name = "Content-Type", Value = "application/vnd.api+json" });
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal("application/vnd.api+json", sent.Single().ContentType);
    }

    [Theory]
    [InlineData(null, null, "None:None")]
    [InlineData("user", null, "user:None")]
    [InlineData("user", "secret", "user:secret")]
    public async Task Webhooks_HttpBasic_SendsNoneForBlankCredentials(string? user, string? password, string expected)
    {
        var c = Webhook(); c.Authentication = "http-basic"; c.Username = user; c.Password = password;
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(c, Resolve, default);
        var value = sent.Single().Headers["Authorization"];
        Assert.StartsWith("Basic ", value);
        Assert.Equal(expected, Encoding.UTF8.GetString(Convert.FromBase64String(value[6..])));
    }

    [Fact]
    public async Task Webhooks_NoAuthentication_SendsNoAuthorization()
    {
        var (executor, sent) = Capture();
        await executor.ExecuteAsync(Webhook(), Resolve, default);
        Assert.False(sent.Single().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Webhooks_HttpDigest_AnswersTheChallenge()
    {
        var c = Webhook("GET"); c.Url = "https://httpbin.org/digest-auth/auth/user/passwd"; c.Authentication = "http-digest"; c.Username = "user"; c.Password = "passwd";
        var (executor, sent) = Capture(custom: request =>
        {
            if (request.Headers.Authorization != null) return null;
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") };
            challenge.Headers.WwwAuthenticate.ParseAdd("Digest realm=\"me@kennethreitz.com\", nonce=\"abc123\", qop=\"auth\", opaque=\"xyz\", algorithm=MD5");
            return challenge;
        });
        var result = await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(2, sent.Count);
        var answer = sent[1].Headers["Authorization"];
        Assert.StartsWith("Digest ", answer);
        Assert.Contains("username=\"user\"", answer);
        Assert.Contains("nonce=\"abc123\"", answer);
        Assert.Contains("opaque=\"xyz\"", answer);
        Assert.Contains("qop=auth", answer);
    }

    [Fact]
    public void Webhooks_DigestResponse_MatchesRfc2617Example()
    {
        // RFC 2617 §3.5: Mufasa / Circle Of Life.
        var header = MakeRequestExecutor.DigestAuthorization("realm=\"testrealm@host.com\", qop=\"auth,auth-int\", nonce=\"dcd98b7102dd2f0e8b11d0f600bfb0c093\", opaque=\"5ccc069c403ebaf9f0171e9517f40e41\"",
            "GET", new Uri("http://www.nowhere.org/dir/index.html"), "Mufasa", "Circle Of Life", cnonce: "0a4f113b");
        Assert.Contains("response=\"6629fae49393a05397450978507c4ef1\"", header);
    }

    [Theory]
    [InlineData("both", true, true)]
    [InlineData("header", true, false)]
    [InlineData("body", false, true)]
    public async Task Webhooks_OAuth2ClientCredentials_PlacesCredentials(string placement, bool inHeader, bool inBody)
    {
        var c = Webhook(); c.Authentication = "oauth2-client"; c.Username = "client"; c.Password = "secret"; c.TokenUrl = "https://auth.example.com/token"; c.OAuthCredentialsPlacement = placement;
        string? tokenBody = null; AuthenticationHeaderValue? tokenAuth = null;
        var (executor, sent) = Capture(custom: request =>
        {
            if (request.RequestUri!.Host != "auth.example.com") return null;
            tokenBody = request.Content!.ReadAsStringAsync().Result; tokenAuth = request.Headers.Authorization;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"tok-1\",\"token_type\":\"bearer\"}") };
        });
        await executor.ExecuteAsync(c, Resolve, default);
        Assert.Equal(inHeader, tokenAuth != null);
        Assert.Equal(inBody, tokenBody!.Contains("client_id=client") && tokenBody.Contains("client_secret=secret"));
        Assert.Contains("grant_type=client_credentials", tokenBody);
        Assert.Equal("Bearer tok-1", sent.Last().Headers["Authorization"]);
    }

    [Fact]
    public async Task Webhooks_OAuth2_WithoutTokenUrl_Fails()
    {
        var c = Webhook(); c.Authentication = "oauth2-client";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Capture().Executor.ExecuteAsync(c, Resolve, default));
    }

    [Fact]
    public async Task Webhooks_JsonResponse_IsTheOutputAndJson()
    {
        var (executor, _) = Capture(body: "{\"id\":7,\"ok\":true}");
        var result = await executor.ExecuteAsync(Webhook(), Resolve, default);
        Assert.Equal("{\"id\":7,\"ok\":true}", result.OutputJson);
        Assert.Equal("{\"id\":7,\"ok\":true}", result.Json);
        Assert.Equal("{\"id\":7,\"ok\":true}", result.Body);
        Assert.True(result.Elapsed >= 0);
    }

    [Fact]
    public async Task Webhooks_TextResponse_IsKeptAsText_WithNoJson()
    {
        var (executor, _) = Capture(body: "OK - invoice queued", mediaType: "text/html");
        var result = await executor.ExecuteAsync(Webhook(), Resolve, default);
        Assert.Equal("\"OK - invoice queued\"", result.OutputJson);
        Assert.Null(result.Json);
        Assert.Equal("OK - invoice queued", result.Body);
    }

    [Fact]
    public async Task Webhooks_ErrorStatus_CompletesTheStepWithTheStatus()
    {
        // Verified in Quickbase 2026-12-09: a Webhooks Make Request to httpbin /status/404 and /status/500 finishes with a
        // green check and output status 404 / 500, content empty; the pipeline goes on. No retry on 5xx.
        var notFound = await Capture(status: 404, body: "", mediaType: "text/plain").Executor.ExecuteAsync(Webhook(), Resolve, default);
        Assert.Equal(404, notFound.StatusCode);
        Assert.Equal("null", notFound.OutputJson);
        var serverError = await Capture(status: 500, body: "boom", mediaType: "text/plain").Executor.ExecuteAsync(Webhook(), Resolve, default);
        Assert.Equal(500, serverError.StatusCode);
    }

    [Fact]
    public void Webhooks_Validation()
    {
        new MakeRequestDefinition { RequestMode = "webhooks", Url = "https://x.test/" }.Validate();
        Assert.Throws<InvalidOperationException>(() => new MakeRequestDefinition { RequestMode = "webhooks" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new MakeRequestDefinition { RequestMode = "webhooks", Url = "https://x.test/", Authentication = "kerberos" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new MakeRequestDefinition { RequestMode = "webhooks", Url = "https://x.test/", OAuthCredentialsPlacement = "query" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new MakeRequestDefinition { RequestMode = "bogus", Url = "https://x.test/" }.Validate());
    }

    // ------------------------------------------------------------------ XML → JSON (Quickbase channel / Webhooks)

    [Fact]
    public void Xml_IsConvertedTheWayQuickbaseDoes()
    {
        const string xml = """
            <?xml version="1.0" ?>
            <qdbapi>
              <action>API_GetUserInfo</action>
              <errcode>0</errcode>
              <errtext>No error</errtext>
              <user id="65658452.u7nr"><firstName>Ann</firstName><lastName/></user>
              <rid>1</rid><rid>2</rid>
            </qdbapi>
            """;
        using var json = JsonDocument.Parse(MakeRequestExecutor.ResponseJson(xml, "application/xml")!);
        var q = json.RootElement.GetProperty("qdbapi");
        Assert.Equal("API_GetUserInfo", q.GetProperty("action").GetString());
        Assert.Equal("0", q.GetProperty("errcode").GetString());
        Assert.Equal("65658452.u7nr", q.GetProperty("user").GetProperty("@id").GetString());
        Assert.Equal("Ann", q.GetProperty("user").GetProperty("firstName").GetString());
        Assert.Equal(JsonValueKind.Null, q.GetProperty("user").GetProperty("lastName").ValueKind);
        Assert.Equal(new[] { "1", "2" }, q.GetProperty("rid").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Xml_TextBesideAttributes_IsHashText()
    {
        using var json = JsonDocument.Parse(MakeRequestExecutor.ResponseJson("<f id=\"6\">Name</f>", null)!);
        Assert.Equal("6", json.RootElement.GetProperty("f").GetProperty("@id").GetString());
        Assert.Equal("Name", json.RootElement.GetProperty("f").GetProperty("#text").GetString());
    }

    [Theory]
    [InlineData("plain text")]
    [InlineData("<not closed")]
    [InlineData("")]
    public void NeitherJsonNorXml_HasNoJson(string body) => Assert.Null(MakeRequestExecutor.ResponseJson(body, "text/plain"));

    [Fact]
    public async Task Webhooks_XmlResponse_BecomesJson()
    {
        var (executor, _) = Capture(body: "<r><ok>1</ok></r>", mediaType: "application/xml");
        var result = await executor.ExecuteAsync(Webhook("GET"), Resolve, default);
        Assert.Equal("{\"r\":{\"ok\":\"1\"}}", result.OutputJson);
    }
}
