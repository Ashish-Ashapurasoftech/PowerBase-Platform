using Microsoft.Extensions.Logging;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Relationships.Queries;

/// <summary>Fills <see cref="RelationshipDto.EmbeddedReportId"/> on the relationships of one table (those it is the parent of).
/// Gives exactly what the child table's report picker would: nothing when the caller may not read reports, and only reports the
/// caller can see. Never fails the relationship list — if the lookup breaks the ids stay empty and the client falls back to the picker.</summary>
public sealed class EmbeddedReportIdsFiller
{
    private readonly IReportRepository _reports;
    private readonly IAppAccessService _access;
    private readonly ILogger<EmbeddedReportIdsFiller> _logger;

    public EmbeddedReportIdsFiller(IReportRepository reports, IAppAccessService access, ILogger<EmbeddedReportIdsFiller> logger)
    {
        _reports = reports;
        _access = access;
        _logger = logger;
    }

    public async Task FillAsync(Guid tablePublicId, IReadOnlyList<RelationshipDto> relationships, CancellationToken ct = default)
    {
        var asParent = relationships.Where(r => r.ParentTablePublicId == tablePublicId).ToList();
        if (asParent.Count == 0) return;

        try
        {
            // The picker endpoint asks for Reports "read" on the table — the child table is in the same app, so the same answer.
            await _access.RequirePermissionByTablePublicIdAsync(tablePublicId, PermissionCodes.ReportsRead, ct);
        }
        catch (UnauthorizedActionException)
        {
            return;
        }

        IReadOnlyDictionary<Guid, Guid> ids;
        try
        {
            ids = await _reports.ListEmbeddedReportIdsAsync(asParent.Select(r => r.PublicId).Distinct().ToList(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not look up the embedded reports of the relationships of table {TableId}; the client reads the report picker instead", tablePublicId);
            return;
        }
        foreach (var rel in asParent)
            if (ids.TryGetValue(rel.PublicId, out var reportId)) rel.EmbeddedReportId = reportId;
    }
}
