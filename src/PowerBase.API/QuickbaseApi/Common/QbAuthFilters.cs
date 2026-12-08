using Microsoft.AspNetCore.Mvc.Filters;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Authentication for Quickbase-compatible REST endpoints. Identity is resolved by the existing JwtMiddleware,
/// which already accepts <c>Authorization: QB-USER-TOKEN pb_ut_...</c> (it takes the last space-separated part)
/// as well as <c>Bearer &lt;jwt&gt;</c>. This filter only answers 401 in Quickbase's error format.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class QbRequireAuthAttribute : ActionFilterAttribute
{
    public QbRequireAuthAttribute() => Order = -100;

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var http = context.HttpContext;
        var header = http.Request.Headers.Authorization.FirstOrDefault();
        // Live realm 2026-12-04: no header → 400; an unknown scheme → 401 "Invalid Authorization."; QB-TEMP-TOKEN we cannot
        // read → 400 "Invalid Authorization"; a user token that does not resolve → 401 "User token is invalid" (files: 400).
        if (string.IsNullOrWhiteSpace(header))
        {
            context.Result = QbErrorBody.Result(400, "Bad Request", "Required header 'authorization' not found");
            return;
        }
        var scheme = header.Trim().Split(' ', 2)[0];
        var isUserToken = scheme.Equals("QB-USER-TOKEN", StringComparison.OrdinalIgnoreCase);
        var isBearer = scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase);   // PowerBase's own JWT (extension)
        var identity = http.RequestServices.GetRequiredService<IQueryContext>();
        var known = identity.UserId > 0 && identity.TenantId > 0;
        if (isBearer && known) return;                       // PowerBase's own sign-in token (extension)
        if (!isUserToken)
        {
            // Live realm: apps / tables answer 403, files "Invalid usertoken", everything else 401 "Invalid Authorization.".
            var path = http.Request.Path;
            context.Result = scheme.Equals("QB-TEMP-TOKEN", StringComparison.OrdinalIgnoreCase)
                ? QbErrorBody.Result(400, "Bad Request", "Invalid Authorization")
                : path.StartsWithSegments("/v1/apps", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/v1/tables", StringComparison.OrdinalIgnoreCase)
                    ? QbErrorBody.Result(403, "Insufficient permissions", "Not enough rights to execute this request.")
                    : path.StartsWithSegments("/v1/files", StringComparison.OrdinalIgnoreCase)
                        ? QbErrorBody.Result(400, "Invalid input", "Invalid usertoken")
                        : QbErrorBody.Result(401, "Unauthorized", "Invalid Authorization.");
            return;
        }
        if (!known) context.Result = TokenInvalid(http);
    }

    /// <summary>Quickbase's answer for a token it does not accept (also a realm that is not the token's).</summary>
    public static Microsoft.AspNetCore.Mvc.ObjectResult TokenInvalid(HttpContext http) =>
        http.Request.Path.StartsWithSegments("/v1/files", StringComparison.OrdinalIgnoreCase)
            ? QbErrorBody.Result(400, "Invalid input", "Invalid usertoken")
            : QbErrorBody.Result(401, "Access denied", "User token is invalid");
}

/// <summary>
/// <c>QB-Realm-Hostname</c> is accepted and ignored (user decision 2026-12-08): the token's tenant is always used, so a
/// caller ported from Quickbase can keep sending its Quickbase realm. <see cref="RealmMatches"/> is kept for reference only.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class QbRealmHostnameAttribute : ActionFilterAttribute
{
    public const string HEADER_NAME = "QB-Realm-Hostname";

    public QbRealmHostnameAttribute() => Order = -90;

    // The header is optional and never rejects: the token alone decides the tenant, like every other PowerBase API.
    // Callers ported from Quickbase keep sending their Quickbase realm (e.g. ysl.quickbase.com) unchanged.
    public override Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next) => next();

    public static bool RealmMatches(string realm, string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return false;
        var value = realm.Trim();
        if (value.Equals(slug, StringComparison.OrdinalIgnoreCase)) return true;
        var firstLabel = value.Split('.', 2)[0];
        return firstLabel.Equals(slug, StringComparison.OrdinalIgnoreCase);
    }
}
