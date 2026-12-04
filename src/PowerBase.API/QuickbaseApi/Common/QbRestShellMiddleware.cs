using System.Text.Json;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Quickbase REST answers that happen before an action runs (live realm 2026-12-04), for /v1/* only:
/// a body sent with a content type other than JSON → 415; an unknown path or a method the path does not take → 404 "Path not found".
/// </summary>
public sealed class QbRestShellMiddleware
{
    private readonly RequestDelegate _next;
    public QbRestShellMiddleware(RequestDelegate next) => _next = next;

    public static bool IsRest(PathString path) => path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsRest(context.Request.Path)) { await _next(context); return; }
        var type = context.Request.ContentType;
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) && !string.IsNullOrWhiteSpace(type)
            && !type.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            await WriteAsync(context, 415, "Unsupported Media Type", $"unsupported media type {type.Split(';')[0].Trim()}");
            return;
        }
        await _next(context);
        if (context.Response.HasStarted || context.Response.ContentLength is > 0) return;
        if (context.Response.StatusCode is 404 or 405)
            await WriteAsync(context, 404, "Not Found", "Path not found");
    }

    private static Task WriteAsync(HttpContext context, int status, string message, string description)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(JsonSerializer.Serialize(new { message, description }));
    }
}
