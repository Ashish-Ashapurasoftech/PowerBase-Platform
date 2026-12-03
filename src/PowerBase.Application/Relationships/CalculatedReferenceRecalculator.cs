using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Formula;

namespace PowerBase.Application.Relationships;

/// <summary>
/// The write paths that store records in bulk without running each record's formulas (file imports, Power Flows creates,
/// bulk upserts and Copy Records) call this after their write has committed, so a calculated Reference — one whose parent
/// is worked out by a formula — still points at the parent its formula returns. See
/// <see cref="CalculatedReferenceResolver.RecalculateRecordsAsync"/>.
/// </summary>
public class CalculatedReferenceRecalculator(
    IAppTableRepository tableRepo,
    IAppFieldRepository fieldRepo,
    IRecordRepository recordRepo,
    IRelationshipRepository relRepo,
    FormulaEngine engine,
    IMessagePublisher? publisher = null,
    IQueryContext? queryContext = null,
    ISearchFieldJobs? fieldJobs = null,
    IUserRepository? userRepo = null,
    IAppUserRepository? appUserRepo = null)
{
    /// <summary>Recalculates the calculated References of <paramref name="recordIds"/>. <paramref name="writtenFids"/> is what the
    /// write set (null for new records). Does nothing, without a query, when the table has no calculated Reference.</summary>
    public virtual Task<int> RecalculateAsync(
        AppTable table, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> recordIds, IReadOnlyCollection<long>? writtenFids,
        CancellationToken ct = default)
    {
        if (recordIds.Count == 0 || CalculatedReferenceResolver.CalculatedFields(fields).Count == 0) return Task.FromResult(0);
        return CalculatedReferenceResolver.RecalculateRecordsAsync(
            table, fields, recordIds, writtenFids, tableRepo, fieldRepo, recordRepo, relRepo, engine, publisher, queryContext, ct, fieldJobs,
            // User conditions in the Reference's dropdown filter compare user ids: a picked user / typed name is resolved first.
            userRepo is null ? null : new ReferenceFilterUsers(userRepo, appUserRepo));
    }
}
