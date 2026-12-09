using PowerBase.Application.Common;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Every Quickbase-compatible request (XML /db/* and REST /v1/*) runs with no SQL command timeout (user decision 2026-12-08):
/// a slow call must still return its answer, never errcode 2 / 500 from a 30 s timeout. The call still stops if the client goes away.
/// </summary>
public sealed class QbNoTimeoutMiddleware
{
    private readonly RequestDelegate _next;
    public QbNoTimeoutMiddleware(RequestDelegate next) => _next = next;

    /// <summary>True for the Quickbase-compatible routes.</summary>
    public static bool IsQuickbaseApi(PathString path) =>
        QbRestShellMiddleware.IsRest(path) || path.StartsWithSegments("/db", StringComparison.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsQuickbaseApi(context.Request.Path)) { await _next(context); return; }
        using (SqlTimeoutScope.NoLimit())
            await _next(context);
    }
}
