using System.Data;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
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
    private readonly IRelationshipRepository? _relRepo;
    private readonly IAppTableRepository? _tableRepo;
    private readonly IAppFieldRepository? _fieldRepo;
    private readonly StoredFormulaEvaluator _evaluator = new();

    public UniqueFormulaGuard(IRecordRepository recordRepo, IAppRepository appRepo, IQueryContext queryContext,
        IComputeSettings? computeSettings = null, IMaterializedFieldState? materialized = null,
        IRelationshipRepository? relRepo = null, IAppTableRepository? tableRepo = null, IAppFieldRepository? fieldRepo = null)
    {
        _recordRepo = recordRepo;
        _appRepo = appRepo;
        _queryContext = queryContext;
        _computeSettings = computeSettings;
        _materialized = materialized;
        _relRepo = relRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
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
        var appByTable = new Dictionary<long, long> { [table.Id] = table.AppId };
        var encryptedApps = app.IsEncrypted ? new HashSet<long> { table.AppId } : new HashSet<long>();
        var sources = await ReferenceSourcesAsync(table, fields, appByTable, encryptedApps, ct);
        var schema = new ComputeSchema(fields, appByTable, encryptedApps,
            new Dictionary<long, string?> { [table.AppId] = app.TimeZoneId }, referenceSources: sources);
        var decision = MaterializeRules.Evaluate(updated, schema);
        if (decision is not { Outcome: MaterializeOutcome.Allowed, Plan: FormulaPlan plan })
            throw Refuse($"'{label}' cannot be unique: {decision.Reason ?? "its value cannot be stored."}");

        if (!checkExisting) return;
        var repeats = await FindRepeatsAsync(table, fields, plan, schema.TimeZoneOf(table.Id), ct);
        if (repeats.Count > 0)
            throw Refuse($"Cannot make '{label}' unique — duplicate values already exist ({string.Join(", ", repeats.Select(v => $"'{v}'"))}). " +
                         "Remove duplicates first.");
    }

    /// <summary>How a formula may read each of the table's Reference fields (see ReferenceFormulaValue). Adds the parent tables' apps to
    /// <paramref name="appByTable"/> / <paramref name="encryptedApps"/>, so an encrypted parent key is decrypted.</summary>
    private async Task<IReadOnlyDictionary<FieldKey, ReferenceKeySource>> ReferenceSourcesAsync(AppTable table, IReadOnlyList<AppField> fields,
        Dictionary<long, long> appByTable, HashSet<long> encryptedApps, CancellationToken ct)
    {
        if (_relRepo is null || _tableRepo is null || _fieldRepo is null || !fields.Any(f => f.TypeCode == "Reference"))
            return new Dictionary<FieldKey, ReferenceKeySource>();
        var rels = await _relRepo.ListByChildTableAsync(table.Id, ct);
        var parentIds = fields.Where(f => f.TypeCode == "Reference")
            .Select(f => FormulaTypeMap.ParseReferenceSettings(f.Settings)?.ParentTableId).OfType<long>().Distinct().ToList();
        var parents = new Dictionary<long, AppTable>();
        var parentFields = new Dictionary<long, IReadOnlyList<AppField>>();
        foreach (var id in parentIds)
        {
            try { parents[id] = await _tableRepo.GetByIdAsync(id, ct); }
            catch (NotFoundException) { continue; }
            parentFields[id] = await _fieldRepo.ListByTableAsync(id, ct);
            appByTable[id] = parents[id].AppId;
            if (parents[id].AppId != table.AppId && (await _appRepo.GetByIdAsync(parents[id].AppId, ct)).IsEncrypted)
                encryptedApps.Add(parents[id].AppId);
        }
        return ReferenceFormulaValue.Sources(fields, rels, parents, parentFields);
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
            var rows = await _recordRepo.ReadRowsForFormulaAsync(table, fields, afterId, ScanPageSize, ct, plan.ParentKeys);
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
