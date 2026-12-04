using System.Data;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.Common;

/// <summary>
/// "Must be unique" on a Formula field (PLAN_Formula_Field_Unique.md, item 1). A formula has no f_ column: its uniqueness is enforced on
/// its stored column c_{fid}, so Unique is accepted only where stored columns exist (Compute on for the tenant) and only for a formula the
/// stored-column rules can keep — one that reads fields of its own record only. With "Check existing entries for duplicate values" the
/// formula is worked out for every record first and repeats refuse the change, exactly as for an ordinary unique field.
/// </summary>
public class UniqueFormulaGuard
{
    /// <summary>Rows read per page by the "Check existing entries" scan.</summary>
    internal const int ScanPageSize = 5_000;
    /// <summary>How many repeated values the refusal names.</summary>
    private const int ValuesNamed = 3;

    private readonly IRecordRepository _recordRepo;
    private readonly IAppRepository _appRepo;
    private readonly IQueryContext _queryContext;
    private readonly IComputeSettings? _computeSettings;
    private readonly IMaterializedFieldState? _materialized;
    private readonly StoredFormulaEvaluator _evaluator = new();

    public UniqueFormulaGuard(IRecordRepository recordRepo, IAppRepository appRepo, IQueryContext queryContext,
        IComputeSettings? computeSettings = null, IMaterializedFieldState? materialized = null)
    {
        _recordRepo = recordRepo;
        _appRepo = appRepo;
        _queryContext = queryContext;
        _computeSettings = computeSettings;
        _materialized = materialized;
    }

    public static bool IsFormula(string typeCode) => typeCode == "Formula" || PhysicalNaming.IsFormulaVariantTypeCode(typeCode);

    /// <summary>
    /// Refuses (ValidationException on IsUnique) a unique formula that cannot be enforced, or — with <paramref name="checkExisting"/> — whose
    /// values already repeat. <paramref name="updated"/> is the field as it will be saved (new expression, IsUnique = true).
    /// </summary>
    public virtual async Task ValidateAsync(AppTable table, AppField updated, IReadOnlyList<AppField> tableFields, string label,
        bool checkExisting, CancellationToken ct = default)
    {
        if (_computeSettings is null || !await _computeSettings.IsComputeEnabledAsync(_queryContext.TenantId, ct))
            throw Refuse($"'{label}' cannot be unique: a formula is checked on its stored column, and stored columns (Compute) are off here.");

        var fields = tableFields.Where(f => f.Id != updated.Id).Append(updated).ToList();
        var app = await _appRepo.GetByIdAsync(table.AppId, ct);
        var schema = new ComputeSchema(fields, new Dictionary<long, long> { [table.Id] = table.AppId },
            app.IsEncrypted ? new HashSet<long> { table.AppId } : new HashSet<long>(),
            new Dictionary<long, string?> { [table.AppId] = app.TimeZoneId });
        var decision = MaterializeRules.Evaluate(updated, schema);
        if (decision is not { Outcome: MaterializeOutcome.Allowed, Plan: FormulaPlan plan })
            throw Refuse($"'{label}' cannot be unique: {decision.Reason ?? "its value cannot be stored."}");

        if (!checkExisting) return;
        var repeats = await FindRepeatsAsync(table, fields, plan, schema.TimeZoneOf(table.Id), ct);
        if (repeats.Count > 0)
            throw Refuse($"Cannot make '{label}' unique — duplicate values already exist ({string.Join(", ", repeats.Select(v => $"'{v}'"))}). " +
                         "Remove duplicates first.");
    }

    /// <summary>After the field is saved Unique: its stored column must be built, whatever the table's size.</summary>
    public virtual Task SwitchOnAsync(long fieldId, IDbTransaction? transaction, CancellationToken ct = default) =>
        _materialized?.SwitchOnForUniqueAsync(fieldId, transaction, ct) ?? Task.CompletedTask;

    /// <summary>The first few values the formula gives more than one record, compared the way the stored column's unique index compares them
    /// (trimmed; text ignoring case, as the column's collation does).</summary>
    private async Task<IReadOnlyList<string>> FindRepeatsAsync(AppTable table, IReadOnlyList<AppField> fields, FormulaPlan plan, TimeZoneInfo timeZone, CancellationToken ct)
    {
        var seen = new HashSet<object>(UniqueValueComparer.Instance);
        var repeats = new List<string>();
        long afterId = 0;
        while (true)
        {
            var rows = await _recordRepo.ReadRowsForFormulaAsync(table, fields, afterId, ScanPageSize, ct);
            if (rows.Count == 0) break;
            foreach (var (_, raw) in _evaluator.Evaluate(plan, fields, rows, timeZone))
            {
                if (StoredFormulaEvaluator.Normalize(StoredFormulaEvaluator.ToStored(raw, plan.ResultType)) is not { } value) continue;
                if (seen.Add(value)) continue;
                var shown = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                if (!repeats.Contains(shown, StringComparer.OrdinalIgnoreCase)) repeats.Add(shown);
                if (repeats.Count >= ValuesNamed) return repeats;
            }
            afterId = Convert.ToInt64(rows[^1]["Id"], System.Globalization.CultureInfo.InvariantCulture);
            if (rows.Count < ScanPageSize) break;
        }
        return repeats;
    }

    private static ValidationException Refuse(string message) =>
        new(new Dictionary<string, string[]> { ["IsUnique"] = [message] });

    /// <summary>Text ignoring case (the c_ column's collation), everything else by value.</summary>
    public sealed class UniqueValueComparer : IEqualityComparer<object>
    {
        public static readonly UniqueValueComparer Instance = new();
        public new bool Equals(object? x, object? y) =>
            x is string a && y is string b ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase) : object.Equals(x, y);
        public int GetHashCode(object obj) =>
            obj is string s ? StringComparer.OrdinalIgnoreCase.GetHashCode(s) : obj.GetHashCode();
    }
}
