using PowerBase.Application.Records.Queries.GetRecord;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Records;

/// <summary>Whether the current user may see one record — exactly the rules a direct read of it applies (view scope, Custom Rules,
/// own records), so a record that read refuses does not exist for them anywhere else either.</summary>
public interface IRecordVisibility
{
    /// <summary>The record's public id from its Record ID#, or null when it does not exist or the user may not see it.</summary>
    Task<Guid?> ResolveViewableAsync(AppTable table, long recordNumber, CancellationToken ct = default);

    Task<bool> IsViewableAsync(AppTable table, Guid recordPublicId, CancellationToken ct = default);
}

public sealed class RecordVisibility(GetRecordQueryHandler getRecord) : IRecordVisibility
{
    public async Task<Guid?> ResolveViewableAsync(AppTable table, long recordNumber, CancellationToken ct = default)
    {
        Guid id;
        try { id = await getRecord.ResolveRecordNumberAsync(table.PublicId, recordNumber, ct); }
        catch (NotFoundException) { return null; }
        return await IsViewableAsync(table, id, ct) ? id : null;
    }

    public async Task<bool> IsViewableAsync(AppTable table, Guid recordPublicId, CancellationToken ct = default)
    {
        try
        {
            await getRecord.HandleAsync(new GetRecordQuery(table.PublicId, recordPublicId), ct);
            return true;
        }
        catch (NotFoundException) { return false; }
    }
}
