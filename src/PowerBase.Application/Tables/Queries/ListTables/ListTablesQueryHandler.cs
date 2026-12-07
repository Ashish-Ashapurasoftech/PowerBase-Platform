using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;

namespace PowerBase.Application.Tables.Queries.ListTables;

public class ListTablesResult
{
    public IReadOnlyList<AppTableListItemDto> Items { get; init; } = Array.Empty<AppTableListItemDto>();
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
}

/// <summary>
/// The "manage tables" listing (the dashboard cards, the Tables settings page, the page title). Asked on every app entry, so it
/// is built from cached reads instead of a paged SQL query with a correlated field count:
/// the table rows (Tables group), the field counts (Fields group) and the record counters (read at most every 5 s per instance,
/// because they move on every record write). Search, filter, sort and paging then happen here, with the same rules the SQL had.
/// </summary>
public class ListTablesQueryHandler
{
    private static readonly HashSet<string> AllowedSortFields =
        new(StringComparer.OrdinalIgnoreCase) { "name", "singularLabel", "recordCount", "fieldCount", "createdOn" };

    private readonly IAppRepository _appRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;

    public ListTablesQueryHandler(IAppRepository appRepo, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo)
    {
        _appRepo = appRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
    }

    public async Task<ListTablesResult> HandleAsync(ListTablesQuery query, CancellationToken ct = default)
    {
        var app = await _appRepo.GetByPublicIdAsync(query.AppPublicId, ct);

        var page = query.Page < 1 ? 1 : query.Page;
        // No upper bound: a caller that needs every table in one request (a picker, a settings page) can ask for it.
        var pageSize = query.PageSize < 1 ? 20 : query.PageSize;
        var sortBy = AllowedSortFields.Contains(query.SortBy) ? query.SortBy : "name";

        var rows = await _tableRepo.ListRowsByAppAsync(app.Id, ct);
        var recordCounts = await _tableRepo.GetRecordCountsByAppAsync(app.Id, ct);
        var fieldCounts = await _fieldRepo.CountVisibleByTableAsync(app.Id, ct);

        IEnumerable<AppTableListRow> matching = rows;
        if (query.IsShowInBar is { } showInBar)
            matching = matching.Where(r => r.IsShowInBar == showInBar);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            matching = matching.Where(r =>
                r.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (r.SingularLabel?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }
        var filtered = matching.ToList();

        var text = StringComparer.InvariantCultureIgnoreCase;
        IOrderedEnumerable<AppTableListRow> ordered = sortBy.ToLowerInvariant() switch
        {
            "singularlabel" => Order(filtered, r => r.SingularLabel ?? string.Empty, text, query.SortDesc),
            "recordcount" => Order(filtered, r => recordCounts.GetValueOrDefault(r.Id), Comparer<int>.Default, query.SortDesc),
            "fieldcount" => Order(filtered, r => fieldCounts.GetValueOrDefault(r.Id), Comparer<int>.Default, query.SortDesc),
            "createdon" => Order(filtered, r => r.CreatedOn, Comparer<DateTime>.Default, query.SortDesc),
            _ => Order(filtered, r => r.Name, text, query.SortDesc),
        };

        // long math: an unbounded pageSize on a high page must not overflow the int offset.
        var offset = (int)Math.Min((long)(page - 1) * pageSize, int.MaxValue);
        var items = ordered
            .ThenBy(r => r.Id) // a stable order for equal keys, as the SQL's ", t.Id" was (always ascending)
            .Skip(offset)
            .Take(pageSize)
            .Select(r => new AppTableListItemDto
            {
                PublicId = r.PublicId,
                Name = r.Name,
                SingularLabel = r.SingularLabel,
                Icon = r.Icon,
                RecordCount = recordCounts.GetValueOrDefault(r.Id),
                FieldCount = fieldCounts.GetValueOrDefault(r.Id),
                IsShowInBar = r.IsShowInBar,
                CreatedOn = r.CreatedOn,
            })
            .ToList();

        return new ListTablesResult { Items = items, Total = filtered.Count, Page = page, PageSize = pageSize };
    }

    private static IOrderedEnumerable<AppTableListRow> Order<TKey>(
        List<AppTableListRow> rows, Func<AppTableListRow, TKey> key, IComparer<TKey> comparer, bool descending) =>
        descending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer);
}
