using PowerBase.Application.Reports.Queries.RunReport;

namespace PowerBase.Application.Common.Interfaces;

/// <summary>
/// Reads the next pages of a Table report ahead, in the background, into the report result cache (<c>ResultCache:Prefetch</c>), as the
/// calling user and with the page size they asked for. Best effort: it never delays, changes or fails the request that triggers it.
/// Every method does nothing while prefetch is off.
/// </summary>
public interface IReportPagePrefetcher
{
    /// <summary>A page was just read from the database (a cache miss) and stored: read the pages after it ahead.
    /// <paramref name="bodyBytes"/> is the size of the answer that was stored (an answer too big for the cache is not read ahead).</summary>
    void QueueAfterRun(RunReportQuery served, int rowsOnPage, int totalCount, bool totalIsCapped, int bodyBytes);

    /// <summary>A page was just answered from the cache (or from a read-ahead that was still running): keep the pages after it ready.</summary>
    void QueueAfterHit(RunReportQuery served, byte[] answer);

    /// <summary>The answer of a read-ahead that is running for this cache key right now (or finished a moment ago), so a request for
    /// that page waits for it instead of reading the same page a second time. Null when none, or when it has no answer to give.
    /// A key holds the data version, so an answer found here is exactly the one a cache hit would give.</summary>
    Task<byte[]?>? InFlight(string cacheKey);
}
