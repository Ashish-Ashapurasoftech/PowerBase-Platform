using PowerBase.Application.Common.Formatting;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>Everything loaded once for one Change Type request (preview or execute).</summary>
public sealed class FieldTypeChangePlan
{
    public required App App { get; init; }
    public required AppTable Table { get; init; }
    public required AppField Field { get; init; }
    public required IReadOnlyList<AppField> TableFields { get; init; }
    public required string TargetTypeCode { get; init; }
    /// <summary>Null when this tenant's catalog has no such type.</summary>
    public FieldType? TargetType { get; init; }
    public required ConversionCheck Check { get; init; }
    public required FieldValueConversionContext ConversionContext { get; init; }
    /// <summary>Facts about the field (system, key, relationship role) the matrix verdict was made from.</summary>
    public FieldConversionConstraints Constraints { get; init; } = FieldConversionConstraints.None;
    /// <summary>Formula → Scalar, Computed → Scalar and an unlinked formula field linking again only: each live record's current value (row Id → value), as a
    /// record read shows it. Soft-deleted records have no live value and are not in it.</summary>
    public IReadOnlyDictionary<long, object?>? EvaluatedValues { get; init; }

    /// <summary>The type the field's values are read as: a Lookup / Summary / Report Link's value type, otherwise the
    /// field's own type.</summary>
    public string SourceValueTypeCode => FieldTypeChangePlanner.SourceValueTypeCodeOf(Field, Constraints);

    public string SourceValueType => FieldTypeConversionMatrix.ValueTypeOf(SourceValueTypeCode);
    public string TargetValueType => FieldTypeConversionMatrix.ValueTypeOf(TargetTypeCode);

    public ConvertedValue Convert(object? raw) => FieldValueConverter.Convert(raw, SourceValueTypeCode, TargetTypeCode, ConversionContext);
}

/// <summary>
/// Loads and checks a Change Type request: the field (which must belong to the table in the route), its app and table,
/// the target type, the matrix verdict, and the conversion context — app date formatting, the users needed for
/// User ↔ Text/Email, and (for a formula, Lookup, Summary or Report Link source) every live record's current value.
/// </summary>
public sealed class FieldTypeChangePlanner
{
    /// <summary>Most distinct stored values read up front to resolve users.</summary>
    private const int MaxDistinctUserValues = 20_000;

    private readonly IAppRepository _appRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IFieldTypeRepository _fieldTypeRepo;
    private readonly IAppUserRepository _appUserRepo;
    private readonly IUserRepository _userRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IFormulaProjector _formulaProjector;
    private readonly IRelationalProjector _relationalProjector;
    private readonly IFieldColumnConversionService _columns;
    private readonly FieldTypeChangeAnalyzer _analyzer;

    public FieldTypeChangePlanner(
        IAppRepository appRepo, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IFieldTypeRepository fieldTypeRepo,
        IAppUserRepository appUserRepo, IUserRepository userRepo, IRecordRepository recordRepo,
        IFormulaProjector formulaProjector, IRelationalProjector relationalProjector,
        IFieldColumnConversionService columns, FieldTypeChangeAnalyzer analyzer)
    {
        _appRepo = appRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _fieldTypeRepo = fieldTypeRepo;
        _appUserRepo = appUserRepo;
        _userRepo = userRepo;
        _recordRepo = recordRepo;
        _formulaProjector = formulaProjector;
        _relationalProjector = relationalProjector;
        _columns = columns;
        _analyzer = analyzer;
    }

    /// <summary>Loads the table and field named in the route; the field must belong to that table.</summary>
    public async Task<(AppTable Table, AppField Field)> LoadFieldAsync(Guid tablePublicId, Guid fieldPublicId, CancellationToken ct)
    {
        var table = await _tableRepo.GetByPublicIdAsync(tablePublicId, ct);
        var field = await _fieldRepo.GetByPublicIdAsync(fieldPublicId, ct) ?? throw new NotFoundException("Field", fieldPublicId);
        if (field.AppTableId != table.Id) throw new NotFoundException("Field", fieldPublicId);
        return (table, field);
    }

    public async Task<FieldTypeChangePlan> BuildAsync(Guid tablePublicId, Guid fieldPublicId, string targetTypeCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetTypeCode))
            throw new ValidationException(new Dictionary<string, string[]> { ["targetTypeCode"] = ["Choose the new field type."] });

        var (table, field) = await LoadFieldAsync(tablePublicId, fieldPublicId, ct);
        var app = await _appRepo.GetByIdAsync(table.AppId, ct);
        var tableFields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        var targetType = await _fieldTypeRepo.GetByCodeAsync(targetTypeCode, ct);

        var constraints = await _analyzer.GetConstraintsAsync(table, field, ct);
        var check = FieldTypeConversionMatrix.Check(field.TypeCode, targetTypeCode, constraints);
        if (check.IsAllowed && targetType is null)
            check = ConversionCheck.Blocked(field.TypeCode, targetTypeCode, $"The {targetTypeCode} field type isn't available in this app.");

        IReadOnlyDictionary<long, object?>? evaluatedValues = null;
        // An unlinked formula field linking again is matched on its results, as Formula → Scalar keeps them.
        if (check.IsAllowed && (check.Kind == ConversionKind.FormulaToScalar
                                || (check.Kind == ConversionKind.ReferenceRelink && FieldTypeConversionMatrix.IsFormula(field.TypeCode))))
            evaluatedValues = await EvaluateFormulaAsync(table, tableFields, field, ct);
        else if (check.IsAllowed && check.Kind == ConversionKind.ComputedToScalar)
            evaluatedValues = await EvaluateComputedAsync(table, tableFields, field, constraints.Role, ct);

        var context = new FieldValueConversionContext
        {
            AppFormatting = DisplayValueFormatter.ParseAppFormatting(app.Formatting),
            TimeZone = PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(app.TimeZoneId),
            // A Lookup's / Report Link's values are read with its source field's settings (a Duration's unit, say), not its own.
            SourceSettingsJson = constraints.Role is RelationshipRole.Lookup or RelationshipRole.ReportLink
                ? constraints.ValueSourceSettingsJson
                : field.Settings,
            TargetSettingsJson = null, // the new type starts from default settings
        };
        if (check.IsAllowed && check.Kind is ConversionKind.ScalarToScalar or ConversionKind.FormulaToScalar or ConversionKind.ComputedToScalar)
            context = await WithUsersAsync(context, app, table, SourceValueTypeCodeOf(field, constraints), targetTypeCode, evaluatedValues, field, ct);

        return new FieldTypeChangePlan
        {
            App = app, Table = table, Field = field, TableFields = tableFields, TargetTypeCode = targetTypeCode,
            TargetType = targetType, Check = check, ConversionContext = context, Constraints = constraints, EvaluatedValues = evaluatedValues,
        };
    }

    /// <summary>The type <paramref name="field"/>'s values are read as: a Lookup / Summary / Report Link's value type
    /// (Text when it can't be told, as the matrix assumes), otherwise the field's own type.</summary>
    internal static string SourceValueTypeCodeOf(AppField field, FieldConversionConstraints constraints) =>
        constraints.ValueTypeCode
        ?? (constraints.Role is RelationshipRole.Lookup or RelationshipRole.Summary or RelationshipRole.ReportLink ? "Text" : field.TypeCode);

    /// <summary>A Lookup / Summary / Report Link's current value for every live record, as a record read shows it:
    /// Lookup and Summary from the relationship projector; Report Link the value it matches on — its source field
    /// (<see cref="Domain.FieldSettings.ReportLinkSettings.SourceFid"/>) or, when that is empty, the record's Id.
    /// Soft-deleted records are not read (they have no live value).</summary>
    public async Task<IReadOnlyDictionary<long, object?>> EvaluateComputedAsync(
        AppTable table, IReadOnlyList<AppField> tableFields, AppField field, RelationshipRole role, CancellationToken ct)
    {
        var rows = await _recordRepo.ListAllRowsDecryptedAsync(table, tableFields, ct);

        Func<int, object?> read;
        switch (role)
        {
            case RelationshipRole.Lookup or RelationshipRole.Summary:
            {
                var relational = await _relationalProjector.ProjectAsync(table, tableFields, rows, ct);
                var fid = field.Fid!.Value;
                read = i => relational[i].GetValueOrDefault(fid);
                break;
            }
            case RelationshipRole.ReportLink:
            {
                var sourceFid = FormulaTypeMap.ParseReportLinkSettings(field.Settings)?.SourceFid;
                var source = sourceFid is null ? null : tableFields.FirstOrDefault(f => f.Fid == sourceFid && f.Id != field.Id);
                if (source is null)
                {
                    read = i => rows[i].GetValueOrDefault("Id");
                }
                else if (PhysicalNaming.IsComputedTypeCode(source.TypeCode))
                {
                    // The source is itself worked out on read (a lookup, summary or formula): read it as a record read does.
                    var relational = await _relationalProjector.ProjectAsync(table, tableFields, rows, ct);
                    var computed = FormulaTypeMap.IsFormulaComputed(source.TypeCode, source.Settings)
                        ? _formulaProjector.Project(tableFields, rows, relational, table)
                        : relational;
                    var fid = source.Fid!.Value;
                    read = i => computed[i].GetValueOrDefault(fid);
                }
                else
                {
                    var column = PhysicalNaming.GetPhysicalColumnName(source);
                    read = i => rows[i].GetValueOrDefault(column);
                }
                break;
            }
            default:
                throw new InvalidOperationException($"A {field.TypeCode} field has no computed values to keep.");
        }

        var values = new Dictionary<long, object?>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (!rows[i].TryGetValue("Id", out var id) || id is null) continue;
            values[System.Convert.ToInt64(id)] = read(i);
        }
        return values;
    }

    /// <summary>Evaluates the formula for every live record, exactly as a record read does (relational values first).</summary>
    private async Task<IReadOnlyDictionary<long, object?>> EvaluateFormulaAsync(
        AppTable table, IReadOnlyList<AppField> tableFields, AppField field, CancellationToken ct)
    {
        var rows = await _recordRepo.ListAllRowsDecryptedAsync(table, tableFields, ct);
        using var _ = PowerBase.Application.Compute.StoredReadExclusion.Everything();   // converted values are the values now, not a stored copy
        var relational = await _relationalProjector.ProjectAsync(table, tableFields, rows, ct);
        var computed = _formulaProjector.Project(tableFields, rows, relational, table);

        var values = new Dictionary<long, object?>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (!rows[i].TryGetValue("Id", out var id) || id is null) continue;
            values[System.Convert.ToInt64(id)] = computed[i].GetValueOrDefault(field.Fid!.Value);
        }
        return values;
    }

    /// <summary>User ↔ Text/Email needs users resolved up front (the converter itself is pure): user Ids already
    /// stored → their emails, and emails found in the text → this app's users only.</summary>
    private async Task<FieldValueConversionContext> WithUsersAsync(
        FieldValueConversionContext context, App app, AppTable table, string sourceValueTypeCode, string targetTypeCode,
        IReadOnlyDictionary<long, object?>? evaluatedValues, AppField field, CancellationToken ct)
    {
        var source = FieldTypeConversionMatrix.ValueTypeOf(sourceValueTypeCode);
        var target = FieldTypeConversionMatrix.ValueTypeOf(targetTypeCode);
        if (source != "User" && target != "User") return context;

        IReadOnlyList<object> distinct = evaluatedValues is not null
            ? evaluatedValues.Values.Where(v => v is not null).Distinct().Take(MaxDistinctUserValues).ToList()!
            : await _columns.ReadDistinctValuesAsync(table, field, MaxDistinctUserValues, ct);

        if (source == "User")
        {
            var ids = distinct.Select(v => long.TryParse(System.Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)?.Split('|')[0], out var id) ? id : (long?)null)
                .OfType<long>().Distinct().ToList();
            var identities = ids.Count == 0 ? new Dictionary<long, UserIdentity>() : await _userRepo.GetIdentitiesByIdsAsync(ids, ct);
            return new FieldValueConversionContext
            {
                AppFormatting = context.AppFormatting, TimeZone = context.TimeZone, SourceSettingsJson = context.SourceSettingsJson, TargetSettingsJson = context.TargetSettingsJson,
                UserEmailsById = identities.ToDictionary(p => p.Key, p => p.Value.Email),
            };
        }

        var appEmails = (await _appUserRepo.ListByAppIdAsync(app.Id, ct))
            .Select(u => u.UserEmail).Where(e => !string.IsNullOrWhiteSpace(e))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var idsByEmail = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in distinct)
        {
            var text = System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            if (source == "RichText") text = HtmlText.ToPlainText(text);
            if (!ContactText.TryExtractEmail(text, out var email) || idsByEmail.ContainsKey(email) || !appEmails.Contains(email)) continue;
            if (await _userRepo.GetByEmailAsync(email, ct) is { } user) idsByEmail[email] = user.Id;
        }
        return new FieldValueConversionContext
        {
            AppFormatting = context.AppFormatting, TimeZone = context.TimeZone, SourceSettingsJson = context.SourceSettingsJson, TargetSettingsJson = context.TargetSettingsJson,
            UserIdsByEmail = idsByEmail,
            // So the preview shows a matched user by email rather than by internal id.
            UserEmailsById = idsByEmail.GroupBy(p => p.Value).ToDictionary(g => g.Key, g => g.First().Key),
        };
    }
}
