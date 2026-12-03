using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PowerBase.Application.QbMigration;
using PowerBase.Infrastructure.QbMigration;

namespace PowerBase.QbMigration.Worker;

// Gate 6 (computed values) lives apart from Commands.cs so the other migration work merges cleanly.
public sealed partial class Commands
{
    public const int DefaultGate6Sample = 50;

    /// <summary>gate6 --run N: computed values of a sample of records per table, QuickBase against the PowerBase API.
    /// Informational and read-only: it never changes a table's status, so it never blocks the reindex.</summary>
    public async Task<int> Gate6Async(long runId, string? apiUrl, int sample, CancellationToken ct)
    {
        await using var runLock = await LockAsync(runId, ct);
        await Gate6CoreAsync(runId, apiUrl, sample, ct);
        return ExitOk;
    }

    /// <summary>The API url: --api, else PowerBase:ApiUrl, else the default PowerBase API host (the one the reindex uses).</summary>
    private string Gate6Api(string? apiUrl) =>
        apiUrl is { Length: > 0 } ? apiUrl : c.Config["PowerBase:ApiUrl"] is { Length: > 0 } configured ? configured : "https://" + QbmSafety.DefaultApiHost;

    private async Task Gate6CoreAsync(long runId, string? apiUrl, int sample, CancellationToken ct)
    {
        var token = c.Config["PowerBase:ApiToken"];
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Gate 6 needs PowerBase:ApiToken (the token the reindex uses).");
        if (sample <= 0) throw new ArgumentException("--gate6-sample must be at least 1.");
        using var api = QbmPowerBaseApi.Create(Gate6Api(apiUrl), c.Config["PowerBase:AllowedApiHosts"], token);
        var state = c.State();
        var run = await state.RunAsync(runId, ct);
        var contexts = await ContextsAsync(run, ct, ["loaded", "validated"]);
        var checker = new QbmComputedValidator(c.QuickBase(), c.Tenant, api);
        int tables = 0, matching = 0, differences = 0, broken = 0;
        foreach (var (tableMapId, ctx) in contexts)
        {
            var r = await checker.CheckTableAsync(ctx, sample, ct, showValues: c.Config.GetValue("Migration:Gate6ShowValues", false));
            if (r.Fields == 0 && r.NotComparableFields == 0) continue;
            tables++;
            if (r.Mismatches == 0 && r.MissingRecords == 0) matching++;
            differences += r.Mismatches;
            broken += r.BrokenFields;
            await state.AddIssuesAsync(runId, tableMapId, null, r.Issues.Select(i => i with { Message = QbmSafety.MaskEmails(i.Message) }).ToList(), ct);
            _log.LogInformation("{Table}: gate 6 {Result}: {Records} records x {Fields} computed fields; {Diff} values differ in {Fields2} field(s), {Broken} formula(s) saved broken, {NotLoaded} stored but not loaded, {Skipped} not comparable, {Missing} record(s) not in PowerBase",
                ctx.PbTable.Name, r.Mismatches == 0 && r.MissingRecords == 0 ? "match" : "DIFFERENCES", r.Records, r.Fields, r.Mismatches, r.FieldsDiffering, r.BrokenFields, r.NotLoadedFields, r.NotComparableFields, r.MissingRecords);
        }
        _log.LogInformation("Gate 6 (informational, computed values): {Matching} of {Tables} tables match; {Diff} differing values, {Broken} broken formula field(s). See qbm.Issue codes QBM_GATE6_* and the report's Computed Values sheet.",
            matching, tables, differences, broken);
    }

    /// <summary>In migrate: gate 6 when a token is configured; a failure is only a warning (gate 6 decides nothing).</summary>
    private async Task TryGate6Async(long runId, string? apiUrl, CancellationToken ct)
    {
        if (!c.Config.GetValue("Migration:Gate6", true)) return;
        if (string.IsNullOrWhiteSpace(c.Config["PowerBase:ApiToken"]))
        {
            _log.LogWarning("Gate 6 (computed values) not run: no PowerBase:ApiToken. Run 'gate6 --run {Run}' once it is set.", runId);
            return;
        }
        try { await Gate6CoreAsync(runId, apiUrl, c.Config.GetValue("Migration:Gate6Sample", DefaultGate6Sample), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Gate 6 (computed values) failed: {Error}. Run 'gate6 --run {Run}' again.", ex.Message, runId);
        }
    }
}
