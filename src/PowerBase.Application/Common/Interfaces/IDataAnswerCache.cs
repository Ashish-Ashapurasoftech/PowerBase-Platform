namespace PowerBase.Application.Common.Interfaces;

/// <summary>
/// The report result cache (<see cref="IReportResultCache"/>: same Redis, same keys of tenant + user + metadata versions + table write
/// stamps, same write quarantine and lifetimes, same <c>ResultCache</c> settings) for the answers of the other data-reading endpoints —
/// the distinct values of a field (<c>records/distinct</c>) and the Reference picker's options (<c>parent-options</c>). They are not reports,
/// so the answer is asked about by a <em>kind</em> and a <em>subject</em> (the table or relationship the call is about) instead of a report id.
/// <para>With <c>ResultCache:Scope = Table</c> an answer lives until a table its SQL read is written (learned from the run, see
/// <see cref="PowerBase.Application.Common.Caching.ReportReadScope"/>); with Tenant scope until any data write in the tenant database.
/// The caller opens a read scope around the run when <see cref="ReportResultLookup.DependencyKey"/> is set and calls <see cref="Store"/> inside
/// it; the run can keep its answer out of the cache by marking the open scope incomplete (a column it decrypted, a choice not tied to the tables).</para>
/// </summary>
public interface IDataAnswerCache
{
    /// <param name="kind">What is asked, e.g. <c>distinct</c> or <c>parent-options</c>.</param>
    /// <param name="subjectPublicId">The table or relationship the question is about.</param>
    /// <param name="question">Every parameter of the call, written out: two calls with the same question and versions get the same answer.</param>
    /// <param name="shape">The question without what only changes the page or the selection, so those calls share one learned table list.</param>
    Task<ReportResultLookup> LookupAsync(string kind, Guid subjectPublicId, string question, string shape, CancellationToken ct = default);

    /// <summary>Stores the finished response body under the lookup's key (see <see cref="IReportResultCache.Store"/>).</summary>
    void Store(ReportResultLookup lookup, byte[] body);
}
