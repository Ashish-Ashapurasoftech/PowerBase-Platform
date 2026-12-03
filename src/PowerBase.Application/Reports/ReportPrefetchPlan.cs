using System.Text.Json;

namespace PowerBase.Application.Reports;

/// <summary>
/// Which pages of a Table report to read ahead after one was answered (see <c>ResultCache:Prefetch</c>), and what can be read back
/// out of an answer that only exists as cached bytes.
/// </summary>
public static class ReportPrefetchPlan
{
    /// <summary>
    /// The page numbers to read ahead after <paramref name="page"/> was answered with <paramref name="rowsOnPage"/> rows: up to
    /// <paramref name="pagesAhead"/> pages, never past the last page. A page with fewer rows than the page size is the last one. When the
    /// total is known and exact, the last page is worked out from it; a page asked "paging only" carries no total (-1) and a capped total is only
    /// "at least this many" — then only the row rule applies, and at worst one page past the end is read and found empty.
    /// </summary>
    public static IReadOnlyList<int> PagesAfter(int page, int pageSize, int rowsOnPage, int totalCount, bool totalIsCapped, int pagesAhead)
    {
        if (page < 1 || pageSize < 1 || pagesAhead < 1 || rowsOnPage < pageSize) return [];

        var count = pagesAhead;
        if (totalCount >= 0 && !totalIsCapped)
        {
            var lastPage = (int)Math.Min(int.MaxValue, ((long)totalCount + pageSize - 1) / pageSize);
            count = Math.Min(count, lastPage - page);
        }
        if (count < 1) return [];
        count = (int)Math.Min(count, (long)int.MaxValue - page);
        return Enumerable.Range(page + 1, count).ToArray();
    }

    /// <summary>The numbers <see cref="PagesAfter"/> needs, read from a run answer's JSON (<c>{"data":{"rows":[…],"totalCount":n,…}}</c>);
    /// null when the bytes are not such an answer.</summary>
    public static (int Rows, int TotalCount, bool TotalIsCapped)? ReadAnswer(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !TryGet(doc.RootElement, "data", out var data) || data.ValueKind != JsonValueKind.Object)
                return null;
            if (!TryGet(data, "rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
            var total = TryGet(data, "totalCount", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var n) ? n : -1;
            var capped = TryGet(data, "totalCountIsCapped", out var c) && c.ValueKind == JsonValueKind.True;
            return (rows.GetArrayLength(), total, capped);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Property names are whatever the API's JSON options write (camelCase by default); read them without caring about case.
    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
