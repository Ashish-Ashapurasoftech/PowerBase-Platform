using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PowerBase.API.Controllers;
using PowerBase.API.Models;
using PowerBase.API.Models.Reports;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.RunReport;
using PowerBase.Domain.Exceptions;

namespace PowerBase.API.Services;

/// <summary>
/// Next-page prefetch of Table reports (<c>ResultCache:Prefetch</c>, <see cref="ReportPrefetchOptions"/>). After page N was answered, the
/// next pages are read in the background, as the same user and tenant (the request's scoped services end with the request, so only plain
/// values are carried over), with the page size the user asked for, and stored in the report result cache under exactly the key the
/// browser's request for them will have — the question the web app sends for a later page of the same list is the same question with
/// only the page changed and the counts / totals skipped ("paging only").
/// <para>Best effort and bounded: a few jobs at a time (per instance and per tenant), each stopped after a time budget, pages one after
/// the other. A page that is already cached is not read again; a job stops when a data write is open, the cache is off or down, the answer
/// is masked, preparing or too big to store, or the last page is reached. Nothing here can fail or delay the request that triggers it.</para>
/// <para>A request for a page that is still being read ahead joins that read (<see cref="InFlight"/>) instead of reading the page again.</para>
/// </summary>
public sealed class ReportPagePrefetcher(
    IServiceScopeFactory scopes,
    IQueryContext queryContext,
    IReportResultCache requestCache,
    ReportPrefetchOptions options,
    ILogger<ReportPagePrefetcher> logger) : IReportPagePrefetcher
{
    /// <summary>A finished read-ahead stays joinable this long, covering the moment between "answer ready" and "answer in Redis".</summary>
    private static readonly TimeSpan KeepAnswer = TimeSpan.FromSeconds(5);
    private const long KindTtlMs = 10 * 60_000;
    private const int MaxKinds = 50_000;

    private static readonly ConcurrentDictionary<string, Task<byte[]?>> Reading = new();
    /// <summary>Whether a report is a Table report (the only kind read ahead), so a cache hit on a Summary / Chart report costs nothing here.</summary>
    private static readonly ConcurrentDictionary<Guid, (bool IsTable, long Until)> Kinds = new();
    private static readonly object Gate = new();
    private static readonly Dictionary<long, int> RunningPerTenant = new();
    private static int _running;

    /// <summary>The job started by the latest queue call on this instance (tests await it).</summary>
    internal Task? LastJob { get; private set; }

    public void QueueAfterRun(RunReportQuery served, int rowsOnPage, int totalCount, bool totalIsCapped, int bodyBytes)
    {
        var ahead = options.EffectivePagesAhead;
        // An answer that is too big to store is not read ahead either: the next pages would not be kept.
        if (ahead < 1 || served.PageSummary || bodyBytes > requestCache.MaxBodyBytes) return;
        RememberKind(served.ReportPublicId, isTable: true);
        var pages = ReportPrefetchPlan.PagesAfter(served.Page, served.PageSize, rowsOnPage, totalCount, totalIsCapped, ahead);
        if (pages.Count > 0) Start(served, pages, answer: null, ahead);
    }

    public void QueueAfterHit(RunReportQuery served, byte[] answer)
    {
        var ahead = options.EffectivePagesAhead;
        if (ahead < 1 || served.PageSummary) return;
        if (Kinds.TryGetValue(served.ReportPublicId, out var kind) && Environment.TickCount64 < kind.Until && !kind.IsTable) return;
        // Which pages follow is worked out in the job (it has to read the answer's rows), off the request.
        Start(served, pages: null, answer, ahead);
    }

    public Task<byte[]?>? InFlight(string cacheKey) =>
        options.EffectivePagesAhead > 0 && Reading.TryGetValue(cacheKey, out var reading) ? reading : null;

    private void Start(RunReportQuery served, IReadOnlyList<int>? pages, byte[]? answer, int ahead)
    {
        var tenantId = queryContext.TenantId;
        var userId = queryContext.UserId;
        // User tokens are integrations and PowerFlow runs are not people paging through a screen: nothing to read ahead for them.
        if (tenantId <= 0 || userId <= 0 || queryContext.IsUserToken || queryContext.IsPipelineExecution) return;
        if (!TryEnter(tenantId, options))
        {
            CacheMetrics.ResultCache("prefetch-skip-busy");
            return;
        }

        try
        {
            var identity = new Identity(userId, queryContext.IsSuperAdmin, queryContext.UserName, queryContext.UserEmail,
                new HashSet<string>(queryContext.Permissions), queryContext.TenantRole);
            // Not flowing the request's execution context: its per-request cache-version scope belongs to a request that is over.
            using (ExecutionContext.SuppressFlow())
            {
                LastJob = Task.Run(() => RunAsync(tenantId, identity, served, pages, answer, ahead));
            }
        }
        catch (Exception ex)
        {
            Leave(tenantId);
            logger.LogDebug(ex, "Page prefetch of report {ReportId} could not be started.", served.ReportPublicId);
        }
    }

    private async Task RunAsync(long tenantId, Identity identity, RunReportQuery served, IReadOnlyList<int>? pages, byte[]? answer, int ahead)
    {
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, options.BudgetSeconds)));
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<IQueryContext>();
            context.SetTenantId(tenantId);
            context.SetUserIdentity(identity.UserId, identity.IsSuperAdmin, identity.UserName, identity.UserEmail, identity.Permissions, identity.TenantRole);

            if (pages is null)
            {
                if (!await IsTableReportAsync(services, served.ReportPublicId, budget.Token)) return;
                var read = answer is null ? null : ReportPrefetchPlan.ReadAnswer(answer);
                if (read is null) return;
                pages = ReportPrefetchPlan.PagesAfter(served.Page, served.PageSize, read.Value.Rows, read.Value.TotalCount, read.Value.TotalIsCapped, ahead);
            }
            await ReadPagesAsync(services, served, pages, budget.Token);
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("Page prefetch of report {ReportId} stopped at its time budget; the rest is read on request.", served.ReportPublicId);
        }
        catch (DomainException ex)
        {
            // Report deleted, access removed, a cost guard said no: nothing to read ahead, and not worth a warning.
            logger.LogDebug(ex, "Page prefetch of report {ReportId} stopped: {Reason}", served.ReportPublicId, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Page prefetch of report {ReportId} for user {UserId} (tenant {TenantId}) failed; pages are read on request.",
                served.ReportPublicId, identity.UserId, tenantId);
        }
        finally
        {
            Leave(tenantId);
        }
    }

    private static async Task ReadPagesAsync(IServiceProvider services, RunReportQuery served, IReadOnlyList<int> pages, CancellationToken ct)
    {
        var cache = services.GetRequiredService<IReportResultCache>();
        var handler = services.GetRequiredService<RunReportQueryHandler>();
        // The same serializer settings MVC writes a response with, so a stored page is byte-for-byte what a request would have sent.
        var json = services.GetService<IOptions<JsonOptions>>()?.Value.JsonSerializerOptions;
        if (json is null) return;

        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            // What the web app asks for a later page of the same list: only the page changes, and the counts / totals it already has are skipped.
            var next = served with { Page = page, SkipCount = true, SkipTotals = true };
            var lookup = await cache.LookupAsync(next.ReportPublicId, ReportsController.ResultQuestion(next), ReportsController.ResultShape(next), ct);
            if (lookup.Key is null) return;        // cache off or down, a write is open or just made, tables not learned: nothing can be stored now
            if (lookup.Body is not null) continue; // already ready

            var reading = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Reading.TryAdd(lookup.Key, reading.Task)) continue; // another job is on this page

            byte[]? body = null;
            var lastPage = false;
            // The tables this read touches are checked against the ones the key was built from (ResultCache:Scope = Table).
            using var reads = ReportReadScope.Begin();
            try
            {
                var result = await handler.HandleAsync(next, ct);
                if (!result.IsTableAnswer || !result.MayCacheResult || result.PreparingPercent is not null) return;
                body = JsonSerializer.SerializeToUtf8Bytes(new ApiResponse<ReportRunResponse>(ReportsController.ToRunResponse(result)), json);
                cache.Store(lookup, body);
                CacheMetrics.ResultCache("prefetch-stored");
                lastPage = result.Items.Count < next.PageSize || body.Length > cache.MaxBodyBytes;
            }
            finally
            {
                reading.TrySetResult(body);
                Forget(lookup.Key, reading.Task);
            }
            if (lastPage) return;
        }
    }

    private static async Task<bool> IsTableReportAsync(IServiceProvider services, Guid reportId, CancellationToken ct)
    {
        if (Kinds.TryGetValue(reportId, out var kind) && Environment.TickCount64 < kind.Until) return kind.IsTable;
        // Per-user visibility, read through the metadata cache (the report run does the same read).
        var report = await services.GetRequiredService<IReportRepository>().GetVisibleReportAsync(reportId, ct);
        if (report is null) return false;
        var isTable = report.ReportType == "Table";
        RememberKind(reportId, isTable);
        return isTable;
    }

    private static void RememberKind(Guid reportId, bool isTable)
    {
        if (Kinds.Count > MaxKinds) Kinds.Clear();
        Kinds[reportId] = (isTable, Environment.TickCount64 + KindTtlMs);
    }

    private static void Forget(string key, Task<byte[]?> reading) =>
        _ = Task.Delay(KeepAnswer).ContinueWith(_ => Reading.TryRemove(new KeyValuePair<string, Task<byte[]?>>(key, reading)), TaskScheduler.Default);

    private static bool TryEnter(long tenantId, ReportPrefetchOptions options)
    {
        lock (Gate)
        {
            RunningPerTenant.TryGetValue(tenantId, out var ofTenant);
            if (_running >= Math.Max(1, options.MaxConcurrent) || ofTenant >= Math.Max(1, options.MaxConcurrentPerTenant)) return false;
            _running++;
            RunningPerTenant[tenantId] = ofTenant + 1;
            return true;
        }
    }

    private static void Leave(long tenantId)
    {
        lock (Gate)
        {
            _running = Math.Max(0, _running - 1);
            if (RunningPerTenant.TryGetValue(tenantId, out var ofTenant))
            {
                if (ofTenant <= 1) RunningPerTenant.Remove(tenantId);
                else RunningPerTenant[tenantId] = ofTenant - 1;
            }
        }
    }

    internal static void ResetForTests()
    {
        Reading.Clear();
        Kinds.Clear();
        lock (Gate)
        {
            RunningPerTenant.Clear();
            _running = 0;
        }
    }

    private sealed record Identity(long UserId, bool IsSuperAdmin, string UserName, string UserEmail, IReadOnlySet<string> Permissions, string TenantRole);
}
