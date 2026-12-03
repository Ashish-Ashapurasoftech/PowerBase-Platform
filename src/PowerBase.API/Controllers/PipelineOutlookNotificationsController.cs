using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Pipelines;
using PowerBase.Application.Pipelines.Outlook;

namespace PowerBase.API.Controllers;

/// <summary>
/// Microsoft Graph change notifications for the Outlook "New Email" trigger (Quickbase's microsoft-outlook webhook). Graph calls it
/// without a user, so it is anonymous; only notifications whose clientState this server signed start anything.
/// </summary>
[ApiController]
[Route("pipelines/outlook/notifications")]
public sealed class PipelineOutlookNotificationsController : ControllerBase
{
    private readonly OutlookNewEmailTriggerWorker _trigger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<PipelineOutlookNotificationsController> _logger;

    public PipelineOutlookNotificationsController(OutlookNewEmailTriggerWorker trigger, IHostApplicationLifetime lifetime,
        ILogger<PipelineOutlookNotificationsController> logger)
    {
        _trigger = trigger; _lifetime = lifetime; _logger = logger;
    }

    /// <summary>
    /// Subscription validation (Graph sends <c>validationToken</c> and expects it back as text within 10 s) and new-mail
    /// notifications (answered 202 at once; the trigger then reads the folder and starts the runs).
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Receive([FromQuery] string? validationToken, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(validationToken)) return Content(validationToken, "text/plain");

        string body;
        using (var reader = new StreamReader(Request.Body)) body = await reader.ReadToEndAsync(ct);
        var targets = Targets(body, _trigger.SubscriptionSecret);
        foreach (var (tenantId, stepPublicId) in targets)
        {
            // Not awaited: Graph wants the answer within 3 s and retries otherwise.
            _ = Task.Run(async () =>
            {
                try { await _trigger.TriggerNowAsync(tenantId, stepPublicId, _lifetime.ApplicationStopping); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Outlook New Email notification for trigger {StepId} could not be handled: {Message}", stepPublicId, ex.Message);
                }
            });
        }
        return Accepted();
    }

    /// <summary>The distinct (tenant, trigger step) pairs of the notifications whose clientState is valid.</summary>
    public static IReadOnlyList<(long TenantId, Guid StepPublicId)> Targets(string body, string secret)
    {
        var result = new List<(long, Guid)>();
        try
        {
            using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (!json.RootElement.TryGetProperty("value", out var items) || items.ValueKind != JsonValueKind.Array) return result;
            foreach (var item in items.EnumerateArray())
            {
                var state = item.TryGetProperty("clientState", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (OutlookNewEmailSubscriptions.Read(state, secret) is { } target && !result.Contains(target)) result.Add(target);
            }
        }
        catch (JsonException) { }
        return result;
    }
}
