using System.Globalization;
using System.Text.Json;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>What a link change wrote: the column counts and the field's new type (meta.AppField), saved together.</summary>
public sealed record ReferenceLinkResult(ColumnConversionResult Columns, FieldTypeMetadata Metadata);

/// <summary>
/// Moves a relationship's reference field between linked and unlinked (docs/reference-change-type-parity-design.md §4, §8).
/// The relationship itself is never touched: it keeps the field by its id (<see cref="Relationship.ReferenceFieldId"/>), and every
/// read already treats a reference field whose type isn't Reference as not linking (<see cref="ReferenceLinkState"/>).
/// Each change is one call to <see cref="IFieldColumnConversionService"/>, which writes the column and the field's new type in one
/// transaction: it either completes or leaves the field and its data as they were. Values are read once before that call (the
/// parents, or the keys to match), the same read-then-write as Formula → Scalar.
/// <list type="bullet">
/// <item><see cref="UnlinkAsync"/>: each record keeps its parent's key value, converted to the new type (unconvertible → blank).</item>
/// <item><see cref="UnlinkToFormulaAsync"/>: a formula type that doesn't fit the key: the column goes, the formula starts empty.</item>
/// <item><see cref="RelinkAsync"/>: each value is matched to the parent's key again (the calculated-reference matching rules).</item>
/// <item><see cref="ToEmptyFormulaAsync"/>: a formula type that fits the key: a calculated Reference with an empty formula, no parents.</item>
/// </list>
/// </summary>
public sealed class ReferenceLinkConverter
{
    private const string ReferenceTypeCode = "Reference";
    private const int RecordIdFid = 3;
    private const int ReadBatch = 1000;
    // Stored as data, like FieldValueConverter's MultiSelect values.
    private static readonly JsonSerializerOptions StoreJsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IFieldColumnConversionService _columns;
    private readonly IRecordRepository _records;
    private readonly IAppTableRepository _tables;
    private readonly IAppFieldRepository _fields;
    private readonly IFieldTypeRepository _fieldTypes;
    private readonly ISchemaEngineService? _schemaEngine;

    public ReferenceLinkConverter(
        IFieldColumnConversionService columns, IRecordRepository records, IAppTableRepository tables, IAppFieldRepository fields,
        IFieldTypeRepository fieldTypes, ISchemaEngineService? schemaEngine = null)
    {
        _columns = columns;
        _records = records;
        _tables = tables;
        _fields = fields;
        _fieldTypes = fieldTypes;
        _schemaEngine = schemaEngine;
    }

    /// <summary>A Reference becomes a regular type that doesn't fit its parent's key: a new column of <paramref name="targetTypeCode"/>
    /// holding each record's parent key value (Record ID# key: the parent's id), converted by <see cref="FieldValueConverter"/>.
    /// Multi-select: each value is one item. Report Link: no column, every value gone (<paramref name="reportLinkSettings"/> are
    /// its link settings). An unlinked Report Link (no column) becomes an empty column of the new type and stays unlinked.</summary>
    public async Task<ReferenceLinkResult> UnlinkAsync(AppTable table, AppField field, Relationship rel, string targetTypeCode, CancellationToken ct,
        string? reportLinkSettings = null, FieldValueConversionContext? context = null)
    {
        var targetType = await TypeAsync(targetTypeCode, ct);

        if (targetTypeCode == FieldTypeConversionMatrix.ReportLinkTypeCode)
        {
            var linkMetadata = Metadata(targetType, targetTypeCode, Keep(field, reportLinkSettings), isRequired: false);
            return new(await _columns.DropAsync(table, field, linkMetadata, ct), linkMetadata);
        }

        if (!HasColumn(field))
        {
            var emptyMetadata = Metadata(targetType, targetTypeCode,
                Keep(field, FieldTypeChangeSettings.Build(field, targetTypeCode, ConversionKind.ReferenceUnlink)), KeepsRequired(field, targetTypeCode));
            return new(await _columns.CreateFromValuesAsync(table, field, emptyMetadata, new Dictionary<long, object?>(), ct), emptyMetadata);
        }

        var (parent, key, keyType) = await ParentKeyAsync(rel, ct);
        var keyContext = With(context, key?.Settings);

        // Every parent the column points at (soft-deleted records too: they are converted like the rest), then their key values.
        var parentIds = new HashSet<long>();
        await _columns.PreviewAsync(table, field, raw =>
        {
            if (AsId(raw) is long id) parentIds.Add(id);
            return ConvertedValue.Empty;
        }, 0, ct);
        var keyByParent = await KeyValuesAsync(parent, key, parentIds, ct);

        ConvertedValue Convert(object? raw)
        {
            if (AsId(raw) is not long id) return ConvertedValue.Empty;
            // Record ID# key: the stored id is the key value (also for a record saved after the read above).
            var keyValue = key is null ? id : keyByParent.GetValueOrDefault(id);
            if (keyValue is null) return new(null, true);
            if (targetTypeCode != "MultiSelect") return FieldValueConverter.Convert(keyValue, keyType, targetTypeCode, keyContext);
            // One item per value, as Quickbase keeps it (not split on ";" as text is).
            return FieldValueConverter.Convert(keyValue, keyType, "Text", keyContext).Value is string text
                ? new(JsonSerializer.Serialize(new[] { text }, StoreJsonOpts), false)
                : new(null, true);
        }

        // A select field's choices are the values it will hold.
        IReadOnlyList<string>? choices = null;
        if (targetTypeCode is "SingleSelect" or "MultiSelect")
        {
            var builder = new SelectChoiceBuilder();
            foreach (var id in parentIds.Order())
            {
                if (Convert(id).Value is not string value) continue;
                if (targetTypeCode == "MultiSelect")
                    foreach (var item in FieldValueConverter.MultiSelectItems(value)) builder.Add(item);
                else
                    builder.Add(value);
            }
            choices = builder.Choices;
        }

        var metadata = Metadata(targetType, targetTypeCode,
            Keep(field, FieldTypeChangeSettings.Build(field, targetTypeCode, ConversionKind.ReferenceUnlink, choices)), KeepsRequired(field, targetTypeCode));
        return new(await _columns.ConvertAsync(table, field, metadata, Convert, ct), metadata);
    }

    /// <summary>A Reference (or an unlinked Report Link) becomes a formula type that doesn't fit the parent's key: the column is
    /// dropped (if there is one) and the field is that formula with an empty formula — blank on every record until one is written.</summary>
    public async Task<ReferenceLinkResult> UnlinkToFormulaAsync(AppTable table, AppField field, Relationship rel, string formulaTypeCode, CancellationToken ct)
    {
        var formulaType = await TypeAsync(formulaTypeCode, ct);
        // A calculated Reference's formula is kept (as Formula → Formula keeps it), now a plain formula of the new type.
        var metadata = Metadata(formulaType, formulaTypeCode,
            Keep(field, FieldTypeChangeSettings.Build(field, formulaTypeCode, ConversionKind.ReferenceUnlinkToFormula)), isRequired: false);
        return new(await _columns.DropAsync(table, field, metadata, ct), metadata);
    }

    /// <summary>An unlinked reference field becomes a regular type that fits the parent's key: each value is converted to the key's
    /// type (Text → Number takes the first number), looked up as the parent's key (text ignoring case; the first parent when two share
    /// it) and stored as that parent's Record ID in a BIGINT column. No match → blank. The field is a Reference again, shown as
    /// <paramref name="targetTypeCode"/>. A formula field's values are its results (<paramref name="evaluatedValues"/>, row Id →
    /// value); an unlinked Report Link has none, so every parent is blank.</summary>
    public async Task<ReferenceLinkResult> RelinkAsync(AppTable table, AppField field, Relationship rel, string targetTypeCode, CancellationToken ct,
        IReadOnlyDictionary<long, object?>? evaluatedValues = null, FieldValueConversionContext? context = null)
    {
        var referenceType = await TypeAsync(ReferenceTypeCode, ct);
        var (parent, key, keyType) = await ParentKeyAsync(rel, ct);
        var valueContext = With(context, field.Settings);
        var sourceTypeCode = field.TypeCode;

        object? TypedKey(object? raw) =>
            IsBlank(raw)
                ? null
                : KeyFieldResolver.ConvertToColumnType(key,
                    CalculatedReferenceResolver.KeyText(FieldValueConverter.Convert(raw, sourceTypeCode, keyType, valueContext).Value));

        var typedKeys = new List<object>();
        if (HasColumn(field))
            await _columns.PreviewAsync(table, field, raw =>
            {
                if (TypedKey(raw) is { } typed) typedKeys.Add(typed);
                return ConvertedValue.Empty;
            }, 0, ct);
        else if (evaluatedValues is not null)
            typedKeys.AddRange(evaluatedValues.Values.Select(TypedKey).OfType<object>());

        var parentIdByKey = typedKeys.Count == 0
            ? new Dictionary<object, long>()
            : await CalculatedReferenceResolver.ParentIdsByKeyAsync(parent, key, typedKeys, _records, ct);

        ConvertedValue Link(object? raw) =>
            TypedKey(raw) is { } typed && parentIdByKey.TryGetValue(typed, out var parentId)
                ? new(parentId, false)
                : new(null, !IsBlank(raw));

        // The Reference settings kept while unlinked come back (dropdown filter, "(original)" field, what it was converted from), as a
        // Reference the user picks, shown as the new type.
        var restored = UnlinkedReferenceSettings.Read(field.Settings) ?? new ReferenceSettings();
        restored.RelationshipId = rel.Id;
        restored.ParentTableId = rel.ParentTableId;
        restored.ResultTypeCode = targetTypeCode;
        restored.FormulaExpression = null;
        restored.FormulaResultType = null;
        var metadata = Metadata(referenceType, ReferenceTypeCode, RelationshipFieldFactory.Serialize(restored), KeepsRequired(field, targetTypeCode));

        ColumnConversionResult result;
        if (HasColumn(field))
            result = await _columns.ConvertAsync(table, field, metadata, Link, ct);
        else
            result = await _columns.CreateFromValuesAsync(table, field, metadata,
                (evaluatedValues ?? new Dictionary<long, object?>()).ToDictionary(p => p.Key, p => Link(p.Value).Value), ct);

        await EnsureReferenceIndexAsync(table, field, referenceType, ct);
        await ClearStaleOriginalsAsync(table, field, restored, ct);
        return new(result, metadata);
    }

    /// <summary>A Reference (or an unlinked reference field) becomes a formula type that fits the parent's key, applied at once as in
    /// Quickbase: the field is a calculated Reference with an empty formula (<see cref="ReferenceSettings.FormulaExpression"/> "",
    /// <see cref="ReferenceSettings.FormulaResultType"/> the formula's type) and every record's parent is blank until a formula is
    /// saved on the field page (UpdateReferenceFormula, which links the records again).</summary>
    public async Task<ReferenceLinkResult> ToEmptyFormulaAsync(AppTable table, AppField field, Relationship rel, string formulaTypeCode, CancellationToken ct)
    {
        var referenceType = await TypeAsync(ReferenceTypeCode, ct);
        // A Reference keeps its settings; an unlinked field gets back the Reference settings it kept.
        var current = field.TypeCode == ReferenceTypeCode
            ? FormulaTypeMap.ParseReferenceSettings(field.Settings)
            : UnlinkedReferenceSettings.Read(field.Settings);
        var settings = current ?? new ReferenceSettings { RelationshipId = rel.Id, ParentTableId = rel.ParentTableId };
        settings.RelationshipId ??= rel.Id;
        settings.ParentTableId ??= rel.ParentTableId;
        settings.ResultTypeCode ??= FieldTypeConversionMatrix.ValueTypeOf(formulaTypeCode);
        settings.FormulaExpression = "";
        settings.FormulaResultType = formulaTypeCode.StartsWith("Formula_", StringComparison.Ordinal) ? formulaTypeCode["Formula_".Length..] : formulaTypeCode;
        var metadata = Metadata(referenceType, ReferenceTypeCode, RelationshipFieldFactory.Serialize(settings), isRequired: false);

        var result = HasColumn(field)
            ? await _columns.ConvertAsync(table, field, metadata, raw => new ConvertedValue(null, !IsBlank(raw)), ct)
            : await _columns.CreateFromValuesAsync(table, field, metadata, new Dictionary<long, object?>(), ct);

        await EnsureReferenceIndexAsync(table, field, referenceType, ct);
        await ClearStaleOriginalsAsync(table, field, settings, ct);
        return new(result, metadata);
    }

    /// <summary>Best effort, after the commit: the "(original)" field still holds the text from before the field was unlinked (or, for an
    /// empty formula, from before it lost its parents), which would show on every record whose parent is blank. Display only, so a failure
    /// is logged and the change stands (the next formula saved rewrites the "(original)" field anyway).</summary>
    private async Task ClearStaleOriginalsAsync(AppTable table, AppField field, ReferenceSettings settings, CancellationToken ct)
    {
        try
        {
            await ClearOriginalsAsync(table, field, settings, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[ReferenceLinkConverter] \"(original)\" values of field {field.Id} not cleared: {ex.Message}");
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>The new type's settings with the Reference settings the field had (or kept while unlinked) under the reserved key, so linking
    /// it again restores them (<see cref="UnlinkedReferenceSettings"/>).</summary>
    private static string? Keep(AppField field, string? newSettings) =>
        UnlinkedReferenceSettings.Attach(newSettings,
            field.TypeCode == ReferenceTypeCode ? field.Settings : UnlinkedReferenceSettings.RawOf(field.Settings));

    /// <summary>A formula, Lookup, Summary or Report Link has no column of its own.</summary>
    private static bool HasColumn(AppField field) => !PhysicalNaming.IsComputedTypeCode(field.TypeCode);

    private static bool IsBlank(object? value) => value is null or DBNull || value is string s && string.IsNullOrWhiteSpace(s);

    /// <summary>"Must be filled in" stays when the new type can be required (the field page's rule).</summary>
    private static bool KeepsRequired(AppField field, string targetTypeCode) =>
        field.IsRequired && !FieldTypeConversionMatrix.IsFormula(targetTypeCode)
        && FieldGeneralSettingsCapability.Resolve(targetTypeCode, null)?.Required != false;

    /// <summary>The field's new type. No default carries over (a parent id or key isn't a default of the new type), and Unique is off:
    /// the values may repeat (the caller says so when the field was unique).</summary>
    private static FieldTypeMetadata Metadata(FieldType type, string typeCode, string? settings, bool isRequired) =>
        new(type.Id, type.SqlDataType, settings, DefaultValue: null, IsUnique: false, isRequired, typeCode);

    private async Task<FieldType> TypeAsync(string code, CancellationToken ct) =>
        await _fieldTypes.GetByCodeAsync(code, ct)
        ?? throw new ValidationException(new Dictionary<string, string[]>
        {
            ["targetTypeCode"] = [$"The {code} field type isn't available in this app."],
        });

    /// <summary>The parent, the key its records are matched on (null = Record ID#) and that key's value type.</summary>
    private async Task<(AppTable Parent, AppField? Key, string KeyType)> ParentKeyAsync(Relationship rel, CancellationToken ct)
    {
        var parent = await _tables.GetByIdAsync(rel.ParentTableId, ct);
        var parentFields = await _fields.ListByTableAsync(parent.Id, ct);
        var key = KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields);
        if (key?.Fid == RecordIdFid) key = null;
        var keyType = FieldValueTypes.ForNewReference(key);
        return (parent, key, keyType == "RecordId" ? "Number" : keyType);
    }

    /// <summary>Each parent's key value (Record ID# key: the id itself). A parent that no longer exists has none.</summary>
    private async Task<Dictionary<long, object?>> KeyValuesAsync(AppTable parent, AppField? key, IReadOnlyCollection<long> parentIds, CancellationToken ct)
    {
        if (key is null) return parentIds.ToDictionary(id => id, id => (object?)id);

        var column = KeyFieldResolver.ColumnName(key);
        var values = new Dictionary<long, object?>(parentIds.Count);
        foreach (var chunk in parentIds.Chunk(ReadBatch))
            foreach (var (id, row) in await _records.GetRowsByIdsAsync(parent, [key], chunk, ct))
                values[id] = row.TryGetValue(column, out var value) && value is not DBNull ? value : null;
        return values;
    }

    private static long? AsId(object? raw) => raw switch
    {
        null or DBNull => null,
        long l => l,
        int i => i,
        decimal d when d == decimal.Truncate(d) => (long)d,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };

    private static FieldValueConversionContext With(FieldValueConversionContext? context, string? sourceSettingsJson) => new()
    {
        AppFormatting = context?.AppFormatting ?? new(),
        TimeZone = context?.TimeZone ?? TimeZoneInfo.Utc,
        SourceSettingsJson = sourceSettingsJson,
        UserIdsByEmail = context?.UserIdsByEmail ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
        UserEmailsById = context?.UserEmailsById ?? new Dictionary<long, string>(),
    };

    /// <summary>The index every relationship read seeks the reference column with (a new column has none). Built after the commit:
    /// it only speeds reads up, so a failure to build it leaves the change in place (saving the relationship builds it again).</summary>
    private async Task EnsureReferenceIndexAsync(AppTable table, AppField field, FieldType referenceType, CancellationToken ct)
    {
        if (_schemaEngine is null) return;
        var asReference = field.Clone();
        asReference.TypeCode = ReferenceTypeCode;
        asReference.FieldTypeId = referenceType.Id;
        try
        {
            await _schemaEngine.AddColumnAsync(table, asReference, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[ReferenceLinkConverter] reference index for field {field.Id} not built: {ex.Message}");
        }
    }

    /// <summary>A calculated Reference's hidden "(original)" field shows its text where the reference is blank; with an empty formula
    /// every parent is blank, so what it kept is cleared (the next formula saved writes it again).</summary>
    private async Task ClearOriginalsAsync(AppTable table, AppField field, ReferenceSettings settings, CancellationToken ct)
    {
        if (settings.OriginalFid is null) return;
        var original = CalculatedReferenceResolver.OriginalFieldOf(settings, await _fields.ListByTableAsync(table.Id, ct));
        if (original is null) return;
        var reference = field.Clone();
        reference.TypeCode = ReferenceTypeCode;
        var kept = await _records.ListUnlinkedOriginalsAsync(table, reference, original, ct: ct);
        if (kept.Count > 0)
            await _records.SetTextColumnAsync(table, original, kept.ToDictionary(k => k.Id, _ => (string?)null), ct);
    }
}
