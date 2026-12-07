using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.ConnectedTables.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.ConnectedTables;

/// <summary>A connected table as the plug-icon markers need it: its destination table and its connected fields. Held by the metadata
/// cache (and its Redis copy, so plain settable properties): read it, never change it.</summary>
public sealed class ConnectedMarkerSource
{
    public long ConnectedTableId { get; set; }
    public long AppTableId { get; set; }
    public List<long> AppFieldIds { get; set; } = [];
}

/// <summary>Which tables of an app are connected and which of their fields are connected fields (the plug icons in the table bar and in
/// field lists). Asked on every page load, so every read in here is a cached one: the connected tables and their field ids
/// (ConnectedTables group), the destination table by id (Tables group) and its fields (Fields group). Nothing goes to SQL once warm.</summary>
public static class ConnectedMarkers
{
    public static async Task<ConnectedMarkersResult> BuildAsync(
        long appId, IConnectedTableRepository connectedTables, IAppTableRepository appTables, IAppFieldRepository appFields, CancellationToken ct)
    {
        var sources = await connectedTables.ListMarkerSourcesAsync(appId, ct);
        if (sources.Count == 0) return new ConnectedMarkersResult([], [], []);

        var tables = new List<Guid>();
        var fields = new List<Guid>();
        var tableFields = new List<ConnectedTableFidsResult>();
        foreach (var source in sources)
        {
            // A destination that is gone (deleted) or not in this app is skipped, as it was when the app's live tables were listed first.
            AppTable destination;
            try { destination = await appTables.GetByIdAsync(source.AppTableId, ct); }
            catch (NotFoundException) { continue; }
            if (destination.AppId != appId) continue;

            tables.Add(destination.PublicId);
            var connectedIds = source.AppFieldIds.ToHashSet();
            var connected = (await appFields.ListByTableAsync(destination.Id, ct) ?? Array.Empty<AppField>())
                .Where(f => connectedIds.Contains(f.Id) && !f.IsDeleted).ToList();
            fields.AddRange(connected.Select(f => f.PublicId));
            tableFields.Add(new ConnectedTableFidsResult(destination.PublicId, connected.Where(f => f.Fid.HasValue).Select(f => f.Fid!.Value).ToList()));
        }
        return new ConnectedMarkersResult(tables, fields, tableFields);
    }
}
