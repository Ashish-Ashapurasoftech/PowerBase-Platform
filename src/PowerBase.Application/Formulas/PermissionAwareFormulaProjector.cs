using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Formulas;

/// <summary>
/// The formula projector as the current USER sees it. A Formula is worked out from the record's real values, so one built on a
/// field the user may not see (Data Permissions › Field access = None) would still show a value derived from it — an Age from a
/// hidden Date of Birth. Here such a formula — one that reads a hidden field directly, or through other formulas — is blank, as
/// the hidden field's own value is. Super Admins and PowerFlow runs (which have their own access guard) get the full answer.
/// Kept as a wrapper, not a change inside <see cref="FormulaProjector"/>, so that file stays as it is.
/// </summary>
public sealed class PermissionAwareFormulaProjector : IFormulaProjector
{
    private readonly IFormulaProjector _inner;
    private readonly IRolePermissionEnforcer _enforcer;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IQueryContext _queryContext;

    /// <summary>Per table, for this request: every field and the Fids hidden from the user.</summary>
    private readonly Dictionary<long, (IReadOnlyList<AppField> All, IReadOnlySet<long> Hidden)> _tables = new();

    public PermissionAwareFormulaProjector(IFormulaProjector inner, IRolePermissionEnforcer enforcer, IAppFieldRepository fieldRepo, IQueryContext queryContext)
    {
        _inner = inner;
        _enforcer = enforcer;
        _fieldRepo = fieldRepo;
        _queryContext = queryContext;
    }

    public IReadOnlyList<IReadOnlyDictionary<long, object?>> Project(
        IReadOnlyList<AppField> fields, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<IReadOnlyDictionary<long, object?>>? seed = null, AppTable? table = null)
    {
        var computed = _inner.Project(fields, rows, seed, table);
        if (table is null || rows.Count == 0 || _queryContext.IsSuperAdmin || _queryContext.IsPipelineExecution) return computed;

        var formulas = fields
            .Where(f => f.Fid.HasValue && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings))
            .Select(f => (long)f.Fid!.Value)
            .ToList();
        if (formulas.Count == 0) return computed;

        var (all, hidden) = HiddenFields(table);
        if (hidden.Count == 0) return computed;

        // A formula depends on a hidden field when its (transitive) dependencies include one. When the dependencies cannot be
        // listed (a field chosen per record), the safe answer is that it might.
        var tainted = formulas
            .Where(fid => _inner.GetFormulaDependencies(all, [fid]) is not { } deps || deps.Overlaps(hidden))
            .ToList();
        if (tainted.Count == 0) return computed;

        var result = new Dictionary<long, object?>[computed.Count];
        for (var i = 0; i < computed.Count; i++)
        {
            result[i] = new Dictionary<long, object?>(computed[i]);
            foreach (var fid in tainted) result[i][fid] = null;
        }
        return result;
    }

    public IReadOnlySet<long>? GetFormulaDependencies(IReadOnlyList<AppField> fields, IEnumerable<long> formulaFids) =>
        _inner.GetFormulaDependencies(fields, formulaFids);

    private (IReadOnlyList<AppField> All, IReadOnlySet<long> Hidden) HiddenFields(AppTable table)
    {
        if (_tables.TryGetValue(table.Id, out var cached)) return cached;
        // Project is not async (it never was); the access comes from the cached permission rows, so this does not wait on I/O in practice.
        var all = _fieldRepo.ListByTableAsync(table.Id).GetAwaiter().GetResult();
        var access = _enforcer.GetTableAccessAsync(table, all).GetAwaiter().GetResult();
        IReadOnlySet<long> hidden = new HashSet<long>();
        if (!access.Unrestricted)
        {
            var visible = access.VisibleFields.Where(f => f.Fid.HasValue).Select(f => (long)f.Fid!.Value).ToHashSet();
            hidden = all.Where(f => f.Fid.HasValue && !visible.Contains(f.Fid.Value)).Select(f => (long)f.Fid!.Value).ToHashSet();
        }
        return _tables[table.Id] = (all, hidden);
    }
}
