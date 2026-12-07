using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines.Outlook;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.API.Pipelines;

/// <summary>
/// Calendar Event Created / Updated / Deleted triggers of the Microsoft Outlook channel. Like Quickbase's (mode "webhook") they are
/// pushed: each active trigger holds a Graph subscription on the events of its calendar (the account's own calendar when blank)
/// for its change type, and every notification starts one PowerFlow run with the event. As in Outlook, creating an event also
/// sends an "updated" notification, so an Updated trigger runs for new events too.
/// </summary>
public sealed class OutlookCalendarTriggerWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private readonly IControlConnectionFactory _control;
    private readonly IServiceProvider _services;
    private readonly ILogger<OutlookCalendarTriggerWorker> _logger;
    private readonly IConfiguration _config;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Id, string Resource, DateTimeOffset ExpiresAt)> _subscriptions = new();

    private static readonly string[] Subtypes =
        [OutlookCalendarStepTypes.EVENT_CREATED, OutlookCalendarStepTypes.EVENT_UPDATED, OutlookCalendarStepTypes.EVENT_DELETED];

    public OutlookCalendarTriggerWorker(IControlConnectionFactory control, IServiceProvider services, ILogger<OutlookCalendarTriggerWorker> logger,
        IConfiguration config)
    {
        _control = control; _services = services; _logger = logger; _config = config;
    }

    private string? NotificationUrl => _config["Microsoft:NotificationUrl"] is { Length: > 0 } url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;
    private string Secret => _config["Microsoft:ClientSecret"] ?? "";

    /// <summary>Graph's "events" resource of the trigger's calendar.</summary>
    public static string Resource(string? calendarId) =>
        string.IsNullOrWhiteSpace(calendarId) ? "me/events" : $"me/calendars('{calendarId.Trim()}')/events";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
                await KeepSubscriptionsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogError(ex, "Outlook calendar trigger check failed."); }
        }
    }

    private async Task KeepSubscriptionsAsync(CancellationToken ct)
    {
        if (NotificationUrl == null) return;
        List<long> tenants;
        await using (var connection = _control.Create())
        {
            await connection.OpenAsync(ct);
            tenants = (await connection.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM meta.Tenant WHERE IsDeleted = 0 AND ProvisioningState = 'Ready'", cancellationToken: ct))).AsList();
        }
        foreach (var tenantId in tenants)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                using var scope = _services.CreateScope();
                scope.ServiceProvider.GetRequiredService<IQueryContext>().SetTenantId(tenantId);
                var pipelines = scope.ServiceProvider.GetRequiredService<IPipelineRepository>();
                foreach (var subtype in Subtypes)
                    foreach (var step in await pipelines.GetActiveRootTriggerStepsAsync(subtype, ct))
                    {
                        try { await EnsureSubscriptionAsync(scope.ServiceProvider, tenantId, step, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogWarning(ex, "Outlook calendar trigger {StepId} could not subscribe: {Message}", step.Id, ex.Message);
                        }
                    }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Outlook calendar trigger check failed for tenant {TenantId}.", tenantId);
            }
        }
    }

    private static OutlookStepConfig Config(PipelineStep step) =>
        JsonSerializer.Deserialize<OutlookStepConfig>(string.IsNullOrWhiteSpace(step.ConfigJson) ? "{}" : step.ConfigJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new OutlookStepConfig();

    private async Task EnsureSubscriptionAsync(IServiceProvider services, long tenantId, PipelineStep step, CancellationToken ct)
    {
        if (NotificationUrl is not { } baseUrl) return;
        var config = Config(step);
        if (config.ConnectionGuid is not Guid connectionId) return;
        var pipelines = services.GetRequiredService<IPipelineRepository>();
        var pipeline = await pipelines.GetByIdAsync(step.PipelineId, ct);
        if (pipeline == null || pipeline.IsDeleted || !pipeline.IsActive) return;

        var resource = Resource(config.CalendarId);
        var now = DateTimeOffset.UtcNow;
        if (_subscriptions.TryGetValue(step.Id, out var held) && held.Resource == resource && held.ExpiresAt - now > OutlookNewEmailSubscriptions.RenewBefore)
            return;

        var notificationUrl = $"{baseUrl}{(baseUrl.Contains('?') ? '&' : '?')}trigger={step.PublicId:N}";
        var tokens = services.GetRequiredService<IOutlookAccountTokens>();
        var mail = services.GetRequiredService<IOutlookMailClient>();
        var token = await tokens.GetAccessTokenAsync(connectionId, pipeline.CreatedBy, ct);
        var expiresAt = now + OutlookNewEmailSubscriptions.Lifetime;
        var existing = (await mail.ListSubscriptionsAsync(token, ct)).FirstOrDefault(s => OutlookNewEmailSubscriptions.SameSubscription(s, resource, notificationUrl));
        var subscription = existing != null
            ? await mail.RenewSubscriptionAsync(token, existing.Id, expiresAt, ct)
            : await mail.CreateSubscriptionAsync(token, resource, notificationUrl,
                OutlookNewEmailSubscriptions.ClientState(tenantId, step.PublicId, Secret), expiresAt, ct,
                OutlookCalendarStepTypes.ChangeType(step.Subtype!));
        _subscriptions[step.Id] = (subscription.Id, resource, subscription.ExpiresAt == DateTimeOffset.MinValue ? expiresAt : subscription.ExpiresAt);
    }

    /// <summary>
    /// A Graph notification for a calendar trigger: starts the run with the event (read now; a deleted event only has its id).
    /// Returns false when the step is not an active calendar trigger (the notification is then the New Email trigger's).
    /// </summary>
    public async Task<bool> HandleAsync(long tenantId, Guid stepPublicId, string changeType, string? eventId, CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IQueryContext>().SetTenantId(tenantId);
        var pipelines = scope.ServiceProvider.GetRequiredService<IPipelineRepository>();
        PipelineStep? step = null;
        foreach (var subtype in Subtypes)
        {
            step = (await pipelines.GetActiveRootTriggerStepsAsync(subtype, ct)).FirstOrDefault(s => s.PublicId == stepPublicId);
            if (step != null) break;
        }
        if (step == null) return false;
        if (!string.Equals(OutlookCalendarStepTypes.ChangeType(step.Subtype!), changeType, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(eventId))
            return true;
        var pipeline = await pipelines.GetByIdAsync(step.PipelineId, ct);
        if (pipeline == null || pipeline.IsDeleted || !pipeline.IsActive) return true;
        var config = Config(step);
        if (config.ConnectionGuid is not Guid connectionId) return true;

        JsonObject calendarEvent;
        if (step.Subtype == OutlookCalendarStepTypes.EVENT_DELETED)
            calendarEvent = new JsonObject { ["id"] = eventId };
        else
        {
            var token = await scope.ServiceProvider.GetRequiredService<IOutlookAccountTokens>().GetAccessTokenAsync(connectionId, pipeline.CreatedBy, ct);
            var calendar = scope.ServiceProvider.GetRequiredService<IOutlookCalendarClient>();
            try { calendarEvent = OutlookCalendarMapper.MapEvent(await calendar.GetEventAsync(token, eventId, ct)); }
            catch (OutlookRemoteException ex)
            {
                // Gone before it could be read (deleted, or created then deleted at once): Quickbase still logs the trigger, with no
                // output and the note "Incomplete incoming trigger: …", and runs no steps (live, 2026-12-07).
                _logger.LogInformation("Outlook calendar trigger {StepId} could not read event {EventId}: {Message}", step.Id, eventId, ex.Message);
                calendarEvent = new JsonObject { ["id"] = eventId, [PowerBase.Application.Pipelines.PipelineEngine.OUTLOOK_INCOMPLETE_MARKER] = true };
            }
        }
        var version = calendarEvent["updated_at"]?.GetValue<string>() ?? (calendarEvent.ContainsKey(PowerBase.Application.Pipelines.PipelineEngine.OUTLOOK_INCOMPLETE_MARKER)
            // Each notification for an event that is already gone is its own run (Quickbase logs the "updated" sent on create and the
            // one sent on delete separately, live 2026-12-07).
            ? "incomplete-" + Guid.NewGuid().ToString("N") : "");
        calendarEvent["TriggerStepId"] = step.Id;
        calendarEvent["TriggerStepRefId"] = step.RefId;
        try
        {
            scope.ServiceProvider.GetRequiredService<IPipelineExecutionQueue>().QueueTask(new PipelineExecutionTask
            {
                TenantId = tenantId,
                PipelineId = step.PipelineId,
                TriggerEvent = step.Subtype!,
                TriggerPayloadJson = calendarEvent.ToJsonString(),
                TriggeredBy = pipeline.CreatedBy,
                CorrelationId = Guid.NewGuid().ToString(),
                Depth = 1,
                MessageId = MessageId(step.PublicId, eventId, version).ToString()
            });
            _logger.LogInformation("Outlook calendar trigger {StepId} started PowerFlow {PipelineId}.", step.Id, step.PipelineId);
        }
        catch (PowerBase.Infrastructure.Pipelines.MessageDeduplicatedException) { /* Graph sent this change twice */ }
        catch (PowerBase.Infrastructure.Pipelines.MessageCollisionException) { }
        return true;
    }

    /// <summary>The same change of the same event maps to the same run id (Graph may repeat a notification).</summary>
    public static Guid MessageId(Guid stepPublicId, string eventId, string version)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"outlook-calendar_{stepPublicId}_{eventId}_{version}"));
        return new Guid(hash.AsSpan(0, 16));
    }
}
