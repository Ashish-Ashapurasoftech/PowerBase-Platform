using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.API.Services;

/// <summary>
/// Runs a read endpoint through the shared answer cache (<see cref="IDataAnswerCache"/>) when it is on: the same user asking the same question
/// again, with no write to a table the answer read and no metadata or permission change, gets the exact bytes sent the first time. Authorization
/// stays where it was — the action's attribute runs before this, and the key holds the user and every permission version.
/// Nothing is cached when the cache is off, Redis is down or the versions are unknown; the run then goes as it always did.
/// </summary>
public static class DataAnswerCaching
{
    /// <param name="run">The call as it was before caching: returns the response object (<c>ApiResponse&lt;…&gt;</c>) the action sends with 200.</param>
    public static async Task<IActionResult> OkAsync(
        ControllerBase controller, string kind, Guid subjectPublicId, string question, string shape, Func<Task<object>> run, CancellationToken ct)
    {
        var services = controller.HttpContext?.RequestServices;
        var cache = services?.GetService(typeof(IDataAnswerCache)) as IDataAnswerCache;
        var lookup = cache is null ? ReportResultLookup.None : await cache.LookupAsync(kind, subjectPublicId, question, shape, ct);
        if (lookup.Body is not null) return new FileContentResult(lookup.Body, "application/json; charset=utf-8");

        // The run is made inside a read scope: with ResultCache:Scope = Table the cache learns from it which tables the answer depends on.
        using var reads = lookup.DependencyKey is null ? null : ReportReadScope.Begin();
        var response = await run();
        if (cache is not null && (lookup.Key is not null || lookup.DependencyKey is not null)
            && (services!.GetService(typeof(IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>)) as IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>)?.Value.JsonSerializerOptions is { } json)
        {
            // The same serializer settings MVC writes the response with, so a cached answer is byte-for-byte what it sent.
            cache.Store(lookup, JsonSerializer.SerializeToUtf8Bytes(response, response.GetType(), json));
        }
        return controller.Ok(response);
    }
}
