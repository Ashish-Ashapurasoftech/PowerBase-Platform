using System.Text.Json;
using Microsoft.Extensions.Logging;
using PowerBase.Application.QbMigration;
using PowerBase.Domain.Entities;

namespace PowerBase.Infrastructure.QbMigration;

/// <summary>Everything a worker needs to load chunks of one table, built once per table.</summary>
public sealed record QbmTableContext(
    long TenantId, long RunId, long TableMapId, string QbTableId, AppTable PbTable, IReadOnlyList<AppField> PbFields,
    IReadOnlyList<QbFieldMapping> Mappings, IReadOnlyDictionary<int, QbmPowerBaseReader.PbReference> ReferencesByKey,
    QbTransformOptions Options, int Tier = 0, IReadOnlyDictionary<int, QbUserReferenceSpec>? UserReferences = null)
{
    /// <summary>The QuickBase fields a query asks for: system fields, stored fields and address parts.</summary>
    public IReadOnlyList<int> SelectFids => Mappings
        .Where(m => m.Action is QbFieldAction.System or QbFieldAction.Load or QbFieldAction.AddressPart)
        .Select(m => m.Qb.Id).Distinct().OrderBy(f => f).ToList();
}

/// <summary>Loads one chunk end to end: read every QuickBase record of the range, resolve users and parent keys for the
/// chunk, transform, write in one transaction. The chunk only counts as done when the write committed; any failure
/// leaves it not done so the queue delivers it again (the write is replay-safe).</summary>
/// <param name="createMissingUsers">QuickBase users with no PowerBase account get an inactive one (see QbmMissingUsers).</param>
public sealed class QbmChunkProcessor(
    IQuickBaseClient client, QbmChunkLoader loader, QbmStateStore store, QbmPowerBaseReader pb, ILogger<QbmChunkProcessor> logger,
    bool createMissingUsers = true)
{
    public enum Outcome { Loaded, AlreadyDone, Split }

    // Parent tables of user-keyed references are read from QuickBase once for the whole process, not once per chunk.
    private readonly QbUserParentIndexes _userParents = new(client);
    private readonly QbmParentKeyCache _parentKeys = new(pb.ParentKeyMapAsync);
    private readonly QbKeyIndexes _selfKeys = new(client); // a table that points at itself by key (Client Weeks)

    public async Task<Outcome> ProcessAsync(QbmTableContext ctx, long chunkId, QbRange range, CancellationToken ct = default)
    {
        if (!await store.StartChunkAsync(chunkId, ct)) return Outcome.AlreadyDone;
        try
        {
            IReadOnlyList<QbRow> rows;
            try
            {
                rows = await new QbChunkReader(client).ReadAsync(ctx.QbTableId, ctx.SelectFids, range, ct);
            }
            catch (QuickBaseTimeoutException ex)
            {
                // QuickBase's advice for a query that keeps timing out: make it smaller.
                if (await store.SplitChunkAsync(chunkId, ct))
                {
                    logger.LogWarning("Chunk {Chunk} ({From}..{To}) timed out twice; split in half", chunkId, range.From, range.To - 1);
                    return Outcome.Split;
                }
                throw new InvalidOperationException($"Chunk {chunkId} timed out and can't be split further.", ex);
            }

            var lookups = await new QbmLookupLoader(pb, _userParents, _parentKeys, _selfKeys, createMissingUsers).LoadAsync(ctx, rows, ct);
            if (pb.MissingUsers.TakeCreated() is { Count: > 0 } created)
                logger.LogInformation("{Table}: {Count} QuickBase user(s) added to the tenant as inactive members (no app access, no email): {Emails}",
                    ctx.PbTable.Name, created.Count, QbmSafety.MaskEmails(string.Join(", ", created)));
            if (pb.MissingUsers.TakeRenamed() is { Count: > 0 } renamed)
                logger.LogInformation("{Table}: {Count} migrated user name(s) set as in QuickBase: user ids {Ids}", ctx.PbTable.Name, renamed.Count,
                    string.Join(", ", renamed));
            if (pb.MissingUsers.TakeStatusSynced() is { Count: > 0 } synced)
                logger.LogInformation("{Table}: {Count} migrated account status(es) set as in QuickBase (Registered): user ids {Ids}",
                    ctx.PbTable.Name, synced.Count, string.Join(", ", synced));
            var transformer = new QbValueTransformer(ctx.Mappings, lookups, ctx.Options, ctx.ReferencesByKey.Keys.ToList());
            var issues = new List<QbIssue>();
            var transformed = rows.Select(r => transformer.Transform(r, issues)).ToList();

            var result = await loader.LoadAsync(ctx.TenantId, ctx.PbTable, ctx.PbFields, chunkId, range, transformed, ct);
            await store.AddIssuesAsync(ctx.RunId, ctx.TableMapId, chunkId, issues, ct);
            logger.LogInformation("Chunk {Chunk} ({From}..{To}) loaded {Rows} rows, {Issues} issues",
                chunkId, range.From, range.To - 1, result.RowsWritten, issues.Count);
            return Outcome.Loaded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.FailChunkAsync(chunkId, ex.Message, CancellationToken.None);
            throw;
        }
    }
}
