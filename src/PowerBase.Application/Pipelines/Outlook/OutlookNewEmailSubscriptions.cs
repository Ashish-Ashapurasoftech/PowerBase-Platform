using System.Security.Cryptography;
using System.Text;

namespace PowerBase.Application.Pipelines.Outlook;

/// <summary>
/// The "New Email" trigger is pushed like Quickbase's (Graph change notifications to a webhook) so a run starts within seconds of the
/// email. Each active trigger holds one Graph subscription for "created" messages of its folder; the subscription's clientState names
/// the tenant and the trigger step and is signed, so the anonymous webhook only acts on notifications for subscriptions this server made.
/// </summary>
public static class OutlookNewEmailSubscriptions
{
    /// <summary>Graph allows at most 4230 minutes for Outlook messages; renewed well before it ends.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(4200);
    public static readonly TimeSpan RenewBefore = TimeSpan.FromHours(12);

    /// <summary>The messages Graph watches: the folder of the trigger (the inbox when blank) of the account or shared mailbox.</summary>
    public static string Resource(string? mailbox, string? folderId)
    {
        var owner = string.IsNullOrWhiteSpace(mailbox) ? "me" : $"users/{mailbox.Trim()}";
        var folder = string.IsNullOrWhiteSpace(folderId) ? "inbox" : folderId.Trim();
        return $"{owner}/mailFolders('{folder}')/messages";
    }

    /// <summary>"{tenantId}.{stepPublicId:N}.{signature}" — at most 128 characters, as Graph requires.</summary>
    public static string ClientState(long tenantId, Guid stepPublicId, string secret)
    {
        var payload = $"{tenantId}.{stepPublicId:N}";
        return $"{payload}.{Sign(payload, secret)}";
    }

    /// <summary>The tenant and trigger step a notification is for, or null when the clientState was not signed by this server.</summary>
    public static (long TenantId, Guid StepPublicId)? Read(string? clientState, string secret)
    {
        var parts = (clientState ?? "").Split('.');
        if (parts.Length != 3 || !long.TryParse(parts[0], out var tenantId) || !Guid.TryParseExact(parts[1], "N", out var stepId)) return null;
        var expected = Encoding.ASCII.GetBytes(Sign($"{parts[0]}.{parts[1]}", secret));
        var actual = Encoding.ASCII.GetBytes(parts[2]);
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? (tenantId, stepId) : null;
    }

    /// <summary>Graph reports a resource with its own casing and quoting ("Users/{id}/Messages/{id}" in a notification,
    /// "me/mailFolders('x')/messages" when listed); a subscription matches when it watches the same folder for the same URL.</summary>
    public static bool SameSubscription(OutlookSubscription existing, string resource, string notificationUrl) =>
        string.Equals(existing.NotificationUrl, notificationUrl, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Normalize(existing.Resource), Normalize(resource), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string resource) => resource.Trim().TrimStart('/').Replace("\"", "'");

    private static string Sign(string payload, string secret)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes("PowerBase.OutlookNewEmail.v1:" + secret), Encoding.UTF8.GetBytes(payload));
        return Convert.ToBase64String(mac, 0, 18).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
