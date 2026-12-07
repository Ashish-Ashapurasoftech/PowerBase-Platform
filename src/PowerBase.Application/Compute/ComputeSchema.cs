using System.Collections.Generic;
using System.Linq;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Compute;

/// <summary>One stored-column node: a field on a table, by Fid. Fid <see cref="RowsFid"/> stands for "a row of the table was created,
/// deleted or restored" (a Summary counts rows, a Lookup blanks when its parent row is deleted).</summary>
public readonly record struct FieldKey(long TableId, int Fid)
{
    public const int RowsFid = 0;
    public static FieldKey Rows(long tableId) => new(tableId, RowsFid);
    public override string ToString() => $"t{TableId}.f{Fid}";
}

/// <summary>
/// The tenant's field metadata as the compute worker sees it: every live field of every live table, with each table's app and whether
/// that app is encrypted. Always read from the PRIMARY (metadata is never read from a replica).
/// </summary>
public sealed class ComputeSchema
{
    private readonly Dictionary<long, List<AppField>> _byTable;
    private readonly Dictionary<FieldKey, AppField> _byKey;
    private readonly IReadOnlyDictionary<long, long> _appByTable;
    private readonly IReadOnlySet<long> _encryptedApps;
    private readonly IReadOnlyDictionary<long, string?>? _timeZoneByApp;
    private readonly IReadOnlyDictionary<FieldKey, ReferenceKeySource> _referenceSources;

    /// <param name="timeZoneByApp">Each app's time zone setting (<c>meta.App.TimeZoneId</c>); an app that is missing or has none computes in UTC.</param>
    /// <param name="referenceSources">How a formula reads each Reference (ReferenceFormulaValue.Sources); a stored formula may read only
    /// those References. Empty (the default) = it may read none.</param>
    public ComputeSchema(IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, long> appByTable, IReadOnlySet<long> encryptedApps,
        IReadOnlyDictionary<long, string?>? timeZoneByApp = null,
        IReadOnlyDictionary<FieldKey, ReferenceKeySource>? referenceSources = null)
    {
        Fields = fields;
        _appByTable = appByTable;
        _encryptedApps = encryptedApps;
        _timeZoneByApp = timeZoneByApp;
        _referenceSources = referenceSources ?? new Dictionary<FieldKey, ReferenceKeySource>();
        _byTable = fields.GroupBy(f => f.AppTableId).ToDictionary(g => g.Key, g => g.ToList());
        _byKey = new Dictionary<FieldKey, AppField>();
        foreach (var f in fields)
            if (f.Fid is int fid) _byKey.TryAdd(new FieldKey(f.AppTableId, fid), f);
    }

    public IReadOnlyList<AppField> Fields { get; }

    public IReadOnlyList<AppField> FieldsOf(long tableId) => _byTable.TryGetValue(tableId, out var list) ? list : [];

    public AppField? Field(long tableId, int fid) => _byKey.GetValueOrDefault(new FieldKey(tableId, fid));

    public bool TableExists(long tableId) => _appByTable.ContainsKey(tableId);

    /// <summary>How a stored formula reads the Reference (its stored Record ID#, or the parent's key field); null = it may not.</summary>
    public ReferenceKeySource? ReferenceSource(AppField reference) =>
        reference.Fid is int fid ? _referenceSources.GetValueOrDefault(new FieldKey(reference.AppTableId, fid)) : null;

    public bool IsAppEncrypted(long tableId) => _appByTable.TryGetValue(tableId, out var appId) && _encryptedApps.Contains(appId);

    /// <summary>The app the table belongs to; null for a table that is gone.</summary>
    public long? AppIdOf(long tableId) => _appByTable.TryGetValue(tableId, out var appId) ? appId : null;

    /// <summary>The time zone the table's app computes in: a stored formula that reads the hour, day or weekday of a timestamp, or builds one
    /// from a date and a time, gives its answer in this zone. UTC for an app with no zone set.</summary>
    public TimeZoneInfo TimeZoneOf(long tableId) =>
        _timeZoneByApp is not null && _appByTable.TryGetValue(tableId, out var appId) && _timeZoneByApp.TryGetValue(appId, out var id)
            ? PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(id)
            : TimeZoneInfo.Utc;

    /// <summary>
    /// Whether the field's column holds ciphertext, so the worker has to decrypt it before computing (the same rule as
    /// FieldEncryptionContext.StoresCiphertext): every non-system, non-exempt field of an encrypted app, otherwise only a field flagged
    /// IsEncrypted. Numbers, dates, booleans, references and users are never encrypted, so SQL reads them as they are.
    /// </summary>
    public bool StoresCiphertext(AppField field) =>
        !field.IsSystem
        && !PowerBase.Domain.Constants.PhysicalNaming.IsEncryptionExemptTypeCode(field.TypeCode)
        && !PowerBase.Domain.Constants.PhysicalNaming.IsComputedTypeCode(field.TypeCode)
        && (IsAppEncrypted(field.AppTableId) || field.IsEncrypted);

    public IReadOnlyDictionary<long, AppField> FieldsByFid(long tableId) =>
        FieldsOf(tableId).Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
}
