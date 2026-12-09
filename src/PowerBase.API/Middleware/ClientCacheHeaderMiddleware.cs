using Microsoft.Extensions.Options;

namespace PowerBase.API.Middleware;

/// <summary>
/// How long the web app may reuse what it has read about metadata (rules, report definitions, relationships, the app, its users, a
/// table's fields) before it asks again. An app setting, so it is tuned on the API without redeploying the web app:
/// <c>ClientCache__MetadataTtlSeconds</c>. The web app learns the value from the <see cref="TtlHeader"/> header of any API response.
/// <para>What it bounds: a change made by ANOTHER user, tab or server job. A change the user makes themself drops the browser's copies at
/// once, whatever this says. The server's own caches are dropped by anybody's change; the browser cannot be told (there is no push
/// channel), so a longer time here means other people's changes show up later, a shorter one means more repeat requests.</para>
/// </summary>
public class ClientCacheOptions
{
    public const string SectionName = "ClientCache";
    public const string TtlHeader = "X-Client-Cache-Ttl";
    public const int DefaultMetadataTtlSeconds = 300;
    public const int MaxMetadataTtlSeconds = 86_400;

    /// <summary>Seconds. 0 = only reads that start together share an answer (the web app keeps a 1.5 s minimum); more than a day is cut to a day.</summary>
    public int MetadataTtlSeconds { get; set; } = DefaultMetadataTtlSeconds;

    /// <summary>The value sent to the web app: the setting kept between 0 and a day.</summary>
    public int EffectiveMetadataTtlSeconds => Math.Clamp(MetadataTtlSeconds, 0, MaxMetadataTtlSeconds);
}

/// <summary>Puts <see cref="ClientCacheOptions.TtlHeader"/> on every response (CORS exposes it to the web app, see Program.cs).</summary>
public class ClientCacheHeaderMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string _value;

    public ClientCacheHeaderMiddleware(RequestDelegate next, IOptions<ClientCacheOptions> options)
    {
        _next = next;
        _value = options.Value.EffectiveMetadataTtlSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.Headers[ClientCacheOptions.TtlHeader] = _value;
        return _next(context);
    }
}
