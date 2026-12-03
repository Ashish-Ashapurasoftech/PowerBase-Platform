using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Pipelines.Outlook;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.API.Pipelines;

/// <summary>
/// "New Email" trigger of the Microsoft Outlook channel. Every minute it reads the messages that arrived in the selected folder
/// (the inbox when blank) since the last check and starts one PowerFlow run per email that passes the step's filters.
/// The first check after the PowerFlow is turned on only records the starting point, so older mail never triggers (Quickbase parity).
/// </summary>
public sealed class OutlookNewEmailTriggerWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private const int MAX_PER_CHECK = 100;
    private readonly IControlConnectionFactory _control;
    private readonly IServiceProvider _services;
    private readonly ILogger<OutlookNewEmailTriggerWorker> _logger;
    private readonly IConfiguration _config;
    /// <summary>One check of a trigger at a time (a webhook notification and the minute check can arrive together).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, SemaphoreSlim> _stepLocks = new();
    /// <summary>The Graph subscription each trigger step holds on this server: id, folder it watches, when it ends.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Id, string Resource, DateTimeOffset ExpiresAt)> _subscriptions = new();

    public OutlookNewEmailTriggerWorker(IControlConnectionFactory control, IServiceProvider services, ILogger<OutlookNewEmailTriggerWorker> logger,
        IConfiguration config)
    {
        _control = control; _services = services; _logger = logger; _config = config;
    }

    /// <summary>Public HTTPS address of <c>POST /pipelines/outlook/notifications</c>; without it the trigger only checks every minute.</summary>
    public string? NotificationUrl => _config["Microsoft:NotificationUrl"] is { Length: > 0 } url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;

    public string SubscriptionSecret => _config["Microsoft:ClientSecret"] ?? "";

    /// <summary>
    /// A Graph notification said a new email is in the trigger's folder: check that trigger now (Quickbase starts the run within
    /// seconds). The same check as the minute one, so filters, the starting point and duplicate protection all apply.
    /// </summary>
    public async Task TriggerNowAsync(long tenantId, Guid stepPublicId, CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IQueryContext>();
        context.SetTenantId(tenantId);
        var pipelines = scope.ServiceProvider.GetRequiredService<IPipelineRepository>();
        var step = (await pipelines.GetActiveRootTriggerStepsAsync(OutlookStepTypes.NEW_EMAIL, ct)).FirstOrDefault(s => s.PublicId == stepPublicId);
        if (step == null) return;
        await CheckStepAsync(scope.ServiceProvider, tenantId, step, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
                await CheckAllTenantsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogError(ex, "Outlook New Email trigger check failed."); }
        }
    }

    private async Task CheckAllTenantsAsync(CancellationToken ct)
    {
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
            try { await CheckTenantAsync(tenantId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Outlook New Email trigger check failed for tenant {TenantId}.", tenantId);
            }
        }
    }

    private async Task CheckTenantAsync(long tenantId, CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<IQueryContext>();
        context.SetTenantId(tenantId);
        var pipelines = scope.ServiceProvider.GetRequiredService<IPipelineRepository>();
        var steps = await pipelines.GetActiveRootTriggerStepsAsync(OutlookStepTypes.NEW_EMAIL, ct);
        if (steps.Count == 0) return;

        // One poller per tenant at a time (several API instances may run).
        var connections = scope.ServiceProvider.GetRequiredService<ITenantConnectionFactory>();
        await using var lockConnection = await connections.CreateAsync(ct);
        await lockConnection.OpenAsync(ct);
        var locked = await lockConnection.QuerySingleAsync<int>(
            "DECLARE @r INT; EXEC @r = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;",
            new { name = $"PB_OutlookNewEmail_Tenant_{tenantId}" });
        if (locked < 0) return;

        foreach (var step in steps)
        {
            if (ct.IsCancellationRequested) return;
            try { await CheckStepAsync(scope.ServiceProvider, tenantId, step, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Outlook New Email trigger {StepId} could not read the mailbox: {Message}", step.Id, ex.Message);
            }
        }
    }

    public async Task CheckStepAsync(IServiceProvider services, long tenantId, PipelineStep step, CancellationToken ct)
    {
        var gate = _stepLocks.GetOrAdd(step.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Read the step again inside the lock: the other check may just have moved its starting point (LastTriggeredOn / RowVersion).
            var pipelines = services.GetRequiredService<IPipelineRepository>();
            var current = (await pipelines.GetActiveRootTriggerStepsAsync(OutlookStepTypes.NEW_EMAIL, ct)).FirstOrDefault(s => s.Id == step.Id);
            if (current == null) return;
            await CheckStepLockedAsync(services, tenantId, current, ct);
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Keeps the trigger's Graph subscription alive: reuses the one Graph already has for this folder and webhook (also after a
    /// restart), renews it before it ends, creates it when missing. A failure only leaves the minute check in charge.
    /// </summary>
    public async Task EnsureSubscriptionAsync(IOutlookMailClient mail, string token, long tenantId, PipelineStep step, string? mailbox, string? folderId,
        CancellationToken ct)
    {
        if (NotificationUrl is not { } baseUrl) return;
        // One URL per trigger: two triggers watching the same folder of the same account (or the same folder through different
        // accounts) each keep their own subscription instead of reusing another trigger's (whose clientState names the other step).
        var notificationUrl = $"{baseUrl}{(baseUrl.Contains('?') ? '&' : '?')}trigger={step.PublicId:N}";
        var resource = OutlookNewEmailSubscriptions.Resource(mailbox, folderId);
        var now = DateTimeOffset.UtcNow;
        if (_subscriptions.TryGetValue(step.Id, out var held) && held.Resource == resource && held.ExpiresAt - now > OutlookNewEmailSubscriptions.RenewBefore)
            return;
        try
        {
            var expiresAt = now + OutlookNewEmailSubscriptions.Lifetime;
            OutlookSubscription? subscription = null;
            if (held.Id is { Length: > 0 } && held.Resource == resource)
            {
                try { subscription = await mail.RenewSubscriptionAsync(token, held.Id, expiresAt, ct); }
                catch (OutlookRemoteException) { subscription = null; }
            }
            if (subscription == null)
            {
                var existing = (await mail.ListSubscriptionsAsync(token, ct)).FirstOrDefault(s => OutlookNewEmailSubscriptions.SameSubscription(s, resource, notificationUrl));
                subscription = existing != null
                    ? await mail.RenewSubscriptionAsync(token, existing.Id, expiresAt, ct)
                    : await mail.CreateSubscriptionAsync(token, resource, notificationUrl,
                        OutlookNewEmailSubscriptions.ClientState(tenantId, step.PublicId, SubscriptionSecret), expiresAt, ct);
            }
            _subscriptions[step.Id] = (subscription.Id, resource, subscription.ExpiresAt == DateTimeOffset.MinValue ? expiresAt : subscription.ExpiresAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _subscriptions.TryRemove(step.Id, out _);
            _logger.LogWarning(ex, "Outlook New Email trigger {StepId} could not subscribe to new mail; checking every minute: {Message}", step.Id, ex.Message);
        }
    }

    private async Task CheckStepLockedAsync(IServiceProvider services, long tenantId, PipelineStep step, CancellationToken ct)
    {
        var pipelines = services.GetRequiredService<IPipelineRepository>();
        var config = JsonSerializer.Deserialize<OutlookStepConfig>(string.IsNullOrWhiteSpace(step.ConfigJson) ? "{}" : step.ConfigJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new OutlookStepConfig();
        if (config.ConnectionGuid is not Guid connectionId) return;
        var pipeline = await pipelines.GetByIdAsync(step.PipelineId, ct);
        if (pipeline == null || pipeline.IsDeleted || !pipeline.IsActive) return;

        var now = DateTime.UtcNow;
        if (step.LastTriggeredOn is not DateTime since)
        {
            // Turned on just now: only mail that arrives from here on starts the PowerFlow.
            await pipelines.UpdateStepLastTriggeredOnAsync(step.Id, null, now, step.RowVersion, ct);
            return;
        }

        var tokens = services.GetRequiredService<IOutlookAccountTokens>();
        var mail = services.GetRequiredService<IOutlookMailClient>();
        var token = await tokens.GetAccessTokenAsync(connectionId, pipeline.CreatedBy, ct);
        var mailbox = string.IsNullOrWhiteSpace(config.SharedMailbox) ? null : config.SharedMailbox.Trim();
        await EnsureSubscriptionAsync(mail, token, tenantId, step, mailbox, config.FolderId, ct);
        var messages = await mail.ListNewMessagesAsync(token, mailbox, config.FolderId, new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc)), MAX_PER_CHECK, ct);
        if (messages.Count == 0) return;

        // Every new email starts a run, as in Quickbase; the run reads the step's filters and is logged as
        // "Discarded due to filter conditions" when they reject the email (PipelineEngine).
        var queue = services.GetRequiredService<IPipelineExecutionQueue>();
        var newest = since;
        foreach (var message in messages)
        {
            if (DateTime.TryParse(message["receivedDateTime"]?.GetValue<string>(), null,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var received) && received > newest)
                newest = received;
            var email = OutlookEmailMapper.MapMessage(message);
            email["TriggerStepId"] = step.Id;
            email["TriggerStepRefId"] = step.RefId;
            var messageId = MessageId(step.PublicId, email["id"]?.GetValue<string>() ?? "");
            try
            {
                queue.QueueTask(new PipelineExecutionTask
                {
                    TenantId = tenantId,
                    PipelineId = step.PipelineId,
                    TriggerEvent = OutlookStepTypes.NEW_EMAIL,
                    TriggerPayloadJson = email.ToJsonString(),
                    TriggeredBy = pipeline.CreatedBy,
                    CorrelationId = Guid.NewGuid().ToString(),
                    Depth = 1,
                    MessageId = messageId.ToString()
                });
                _logger.LogInformation("Outlook New Email trigger {StepId} started PowerFlow {PipelineId}.", step.Id, step.PipelineId);
            }
            catch (PowerBase.Infrastructure.Pipelines.MessageDeduplicatedException) { /* this email already started the PowerFlow */ }
            catch (PowerBase.Infrastructure.Pipelines.MessageCollisionException)
            {
                // Also already started: the check re-reads the email received at the starting point ("ge"), and by then Graph
                // reports it changed (last_modified_date_time, is_read …). Must not stop the newer emails behind it.
            }
        }
        if (newest > since) await pipelines.UpdateStepLastTriggeredOnAsync(step.Id, step.LastTriggeredOn, newest, step.RowVersion, ct);
    }

    internal static IncomingWebhookConfig? ReadFilter(string? configJson) => OutlookFilters.Read(configJson);

    /// <summary>The same email always maps to the same run id, so a message is never processed twice.</summary>
    internal static Guid MessageId(Guid stepPublicId, string emailId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"outlook-new-email_{stepPublicId}_{emailId}"));
        return new Guid(hash.AsSpan(0, 16));
    }
}
