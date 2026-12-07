using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// Microsoft Graph calendar reads and writes for the PowerFlows Calendar Event steps. Events are read in UTC
/// (Prefer: outlook.timezone="UTC"), as Quickbase shows them. Errors use Quickbase's wording.
/// </summary>
public sealed class OutlookGraphCalendarClient : IOutlookCalendarClient
{
    private readonly IHttpClientFactory _clients;
    private readonly string _graph;

    public OutlookGraphCalendarClient(IHttpClientFactory clients, IConfiguration config)
    {
        _clients = clients;
        _graph = (config["Microsoft:GraphBaseUrl"] ?? "https://graph.microsoft.com/v1.0").TrimEnd('/');
    }

    private static string Id(string id) => Uri.EscapeDataString(id);
    private string Events(string? calendarId) => string.IsNullOrWhiteSpace(calendarId) ? $"{_graph}/me/events" : $"{_graph}/me/calendars/{Id(calendarId.Trim())}/events";
    private const string Select = "$select=" + OutlookCalendarMapper.EventSelect;

    public async Task<IReadOnlyList<OutlookCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken ct) =>
        (await PageAsync(accessToken, $"{_graph}/me/calendars?$select=id,name&$top=250", null, ct))
            .Select(c => new OutlookCalendarInfo(c["id"]?.GetValue<string>() ?? "", c["name"]?.GetValue<string>() ?? "")).ToList();

    public async Task<IReadOnlyList<OutlookCalendarInfo>> ListTimeZonesAsync(string accessToken, CancellationToken ct)
    {
        var page = await SendAsync(accessToken, HttpMethod.Get, $"{_graph}/me/outlook/supportedTimeZones(TimeZoneStandard=microsoft.graph.timeZoneStandard'Windows')", null, ct) as JsonObject;
        return (page?["value"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(z => new OutlookCalendarInfo(z["alias"]?.GetValue<string>() ?? "", z["displayName"]?.GetValue<string>() ?? "")).ToList();
    }

    public async Task<JsonObject> GetEventAsync(string accessToken, string eventId, CancellationToken ct) =>
        await SendAsync(accessToken, HttpMethod.Get, $"{_graph}/me/events/{Id(eventId)}?{Select}", null, ct) as JsonObject
        ?? throw new OutlookRemoteException("Remote service reported an error: empty response");

    public async Task<JsonObject> CreateEventAsync(string accessToken, string? calendarId, JsonObject graphEvent, CancellationToken ct)
    {
        var created = await SendAsync(accessToken, HttpMethod.Post, Events(calendarId), graphEvent, ct) as JsonObject
            ?? throw new OutlookRemoteException("Remote service reported an error: empty response");
        // The POST answer has the event in the zone it was sent in; read it back in UTC with the exported fields.
        return created["id"]?.GetValue<string>() is { } id ? await GetEventAsync(accessToken, id, ct) : created;
    }

    public async Task<JsonObject> UpdateEventAsync(string accessToken, string eventId, JsonObject changes, CancellationToken ct)
    {
        await SendAsync(accessToken, HttpMethod.Patch, $"{_graph}/me/events/{Id(eventId)}", changes, ct);
        return await GetEventAsync(accessToken, eventId, ct);
    }

    public async Task DeleteEventAsync(string accessToken, string eventId, CancellationToken ct) =>
        await SendAsync(accessToken, HttpMethod.Delete, $"{_graph}/me/events/{Id(eventId)}", null, ct);

    public async Task<IReadOnlyList<JsonObject>> SearchEventsAsync(string accessToken, string? calendarId, string? subject, int? limit, CancellationToken ct)
    {
        var top = limit is > 0 and < 250 ? limit.Value : 250;
        var url = $"{Events(calendarId)}?{Select}&$top={top}";
        if (!string.IsNullOrWhiteSpace(subject))
            url += "&$filter=" + Uri.EscapeDataString($"contains(subject,'{subject.Replace("'", "''")}')");
        return await PageAsync(accessToken, url, limit, ct);
    }

    private async Task<IReadOnlyList<JsonObject>> PageAsync(string accessToken, string url, int? limit, CancellationToken ct)
    {
        var result = new List<JsonObject>();
        string? next = url;
        while (next != null && (limit is null || result.Count < limit))
        {
            var page = await SendAsync(accessToken, HttpMethod.Get, next, null, ct) as JsonObject;
            foreach (var item in (page?["value"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (limit is not null && result.Count >= limit) break;
                result.Add((JsonObject)item.DeepClone());
            }
            next = page?["@odata.nextLink"]?.GetValue<string>();
        }
        return result;
    }

    private async Task<JsonNode?> SendAsync(string accessToken, HttpMethod method, string url, JsonNode? body, CancellationToken ct)
    {
        using var client = _clients.CreateClient(OutlookGraphMailSender.HTTP_CLIENT_NAME);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("Prefer", "outlook.timezone=\"UTC\"");
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw await OutlookGraphMailClient.ErrorAsync(response, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }
}
