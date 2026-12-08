using PowerBase.Domain.Entities;

namespace PowerBase.Application.Formulas;

/// <summary>
/// Computes Formula-field values for already-fetched record rows (compute-on-read).
/// Formula fields have no physical column, so their values are projected in after
/// the repository returns base rows.
/// </summary>
public interface IFormulaProjector
{
    /// <summary>
    /// Returns a list parallel to <paramref name="rows"/>; each entry maps a Formula
    /// field's Fid to its computed value (or null on blank/error). Returns empty maps
    /// when the table has no Formula fields.
    /// </summary>
    /// <param name="seed">
    /// Optional per-row precomputed values (e.g. Lookup/Summary from the relationship projector),
    /// merged into the output and made available to formulas that reference those fields.
    /// </param>
    /// <param name="table">
    /// Optional owning table, used to surface <c>AppID()</c>/<c>Dbid()</c> to formulas. When null
    /// those functions resolve to empty text.
    /// </param>
    IReadOnlyList<IReadOnlyDictionary<long, object?>> Project(
        IReadOnlyList<AppField> fields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<IReadOnlyDictionary<long, object?>>? seed = null,
        AppTable? table = null);

    /// <summary>
    /// <see cref="Project"/> for a caller that can await. The implementation loads what the evaluation would otherwise wait for with a
    /// blocking call (app public id, app variables, the users the formulas read) first, without blocking, then evaluates on what is
    /// in memory. Same result as <see cref="Project"/>; the default just calls it.
    /// </summary>
    Task<IReadOnlyList<IReadOnlyDictionary<long, object?>>> ProjectAsync(
        IReadOnlyList<AppField> fields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<IReadOnlyDictionary<long, object?>>? seed = null,
        AppTable? table = null,
        CancellationToken ct = default) => Task.FromResult(Project(fields, rows, seed, table));

    /// <summary>
    /// The Fids the given Formula fields read, transitively: the formulas themselves, every field they reference, and the
    /// fields those formulas (if computed) reference in turn. Lets a caller that only needs some formulas' values (a filter)
    /// know whether they depend on a Lookup / Summary / Reference, or other formulas, before paying to project those.
    /// Null when the dependencies cannot be determined — the caller must then project everything.
    /// </summary>
    IReadOnlySet<long>? GetFormulaDependencies(IReadOnlyList<AppField> fields, IEnumerable<long> formulaFids) => null;

    /// <summary>
    /// True once a <see cref="Project"/> of this projector hit a cross-table limit (the 500-query budget, or the 1,000-row cap of a
    /// GetRecords-style query): some formula values were computed from an empty or partial read. The values returned are unchanged;
    /// this only makes the truncation observable to a caller that wants to flag the result as incomplete. Sticky for the projector's
    /// lifetime (one request or job scope).
    /// </summary>
    bool CrossTableIncomplete => false;
}
