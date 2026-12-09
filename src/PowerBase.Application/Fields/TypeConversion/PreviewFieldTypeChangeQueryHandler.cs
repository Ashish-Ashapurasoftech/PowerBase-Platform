using PowerBase.Application.Common.Interfaces;
namespace PowerBase.Application.Fields.TypeConversion;

public sealed record PreviewFieldTypeChangeQuery(Guid TablePublicId, Guid FieldPublicId, string TargetTypeCode, LookupTargetDto? LookupTarget = null);

/// <summary>
/// What Change Type would do, without changing anything: record counts, how many values become blank, a before →
/// after sample, Unique conflicts, and every dependent (blocking Summaries, formulas that stop compiling, Lookups and
/// Summaries that follow the new type, reports/forms/rules that use the field).
/// </summary>
public sealed class PreviewFieldTypeChangeQueryHandler
{
    public const int SampleSize = 10;

    private readonly FieldTypeChangePlanner _planner;
    private readonly FieldTypeChangeAnalyzer _analyzer;
    private readonly IFieldColumnConversionService _columns;
    private readonly IAppTableRepository? _tableRepo;
    private readonly IRelationshipRepository? _relRepo;
    private readonly IAppFieldRepository? _fieldRepo;

    public PreviewFieldTypeChangeQueryHandler(FieldTypeChangePlanner planner, FieldTypeChangeAnalyzer analyzer, IFieldColumnConversionService columns,
        IAppTableRepository? tableRepo = null, IRelationshipRepository? relRepo = null, IAppFieldRepository? fieldRepo = null)
    {
        _tableRepo = tableRepo;
        _relRepo = relRepo;
        _fieldRepo = fieldRepo;
        _planner = planner;
        _analyzer = analyzer;
        _columns = columns;
    }

    public async Task<FieldTypeChangePreviewDto> HandleAsync(PreviewFieldTypeChangeQuery query, CancellationToken ct = default)
    {
        var plan = await _planner.BuildAsync(query.TablePublicId, query.FieldPublicId, query.TargetTypeCode, ct);
        if (!plan.Check.IsAllowed)
            return new FieldTypeChangePreviewDto
            {
                SourceTypeCode = plan.Field.TypeCode, TargetTypeCode = plan.TargetTypeCode, CanChange = false,
                Blockers = [plan.Check.BlockedReason!],
            };

        var kind = plan.Check.Kind!.Value;
        // Change Type → Lookup: the pickers' choice is checked first; without one (or with a bad one) nothing else is worked out.
        string? lookupSettings = null;
        string? lookupWarning = null;
        if (kind == ConversionKind.ToLookup)
        {
            try
            {
                var built = await LookupBuilder().BuildAsync(plan.Table, plan.Field, query.LookupTarget, ct);
                lookupSettings = built.SettingsJson;
                lookupWarning = LookupWarning(LookupTargetBuilder.Display(built.Source), built.Parent.Name);
            }
            catch (PowerBase.Domain.Exceptions.ValidationException ex)
            {
                return new FieldTypeChangePreviewDto
                {
                    SourceTypeCode = plan.Field.TypeCode, TargetTypeCode = plan.TargetTypeCode, Kind = kind.ToString(),
                    DataLoss = plan.Check.Loss.ToString(), CanChange = false,
                    Blockers = ex.Errors.Values.SelectMany(v => v).ToList(),
                };
            }
        }
        // A reference link change (unlink, relink, a formula type) is applied at once with only the page's caution, as in Quickbase
        // (spec §8.1): the preview shows no warnings or counts. Its analyzer blockers still show, as apply refuses on them.
        var isLinkChange = ChangeFieldTypeCommandHandler.IsLinkChange(kind);
        // A reference retype (and a formula type that fits the key, which keeps the field a Reference) changes no type that dependents
        // follow, and apply skips the analyzer, so the preview lists no dependents or analyzer blockers.
        var impact = ChangeFieldTypeCommandHandler.SkipsAnalyzer(kind, plan.Field)
            ? new FieldTypeChangeImpact()
            : await _analyzer.AnalyzeAsync(plan.App, plan.Table, plan.Field, plan.TableFields, plan.TargetTypeCode,
                lookupSettings ?? FieldTypeChangeSettings.Build(plan.Field, plan.TargetTypeCode, kind), ct);

        FieldTypeChangeDryRunResult? dryRun = null;
        // A reference retype changes settings only: there are no values to convert, so no dry run.
        if (impact.Blockers.Count == 0 && kind != ConversionKind.ReferenceRetype && !isLinkChange)
            dryRun = await FieldTypeChangeDryRun.RunAsync(plan, _columns, SampleSize, ct);
        if (impact.IsUniqueLocked && dryRun is not null && FieldTypeChangeAnalyzer.KeyDuplicatesBlocker(plan.Field, dryRun.DuplicateValues) is { } keyBlocker)
            impact.Blockers.Add(keyBlocker);

        return new FieldTypeChangePreviewDto
        {
            SourceTypeCode = plan.Field.TypeCode,
            TargetTypeCode = plan.TargetTypeCode,
            Kind = kind.ToString(),
            DataLoss = plan.Check.Loss.ToString(),
            CanChange = impact.Blockers.Count == 0,
            Blockers = impact.Blockers,
            Warnings = isLinkChange ? [] : WithLookupWarning(await BuildWarningsAsync(plan, impact, dryRun, ct), lookupWarning, impact),
            TotalRecords = dryRun?.TotalRows ?? 0,
            NonEmpty = dryRun?.NonEmpty ?? 0,
            WillBecomeBlank = dryRun?.WillBecomeBlank ?? 0,
            Samples = dryRun?.Samples.Select(s => new FieldTypeChangeSampleDto(s.RowId,
                FieldTypeChangeWarnings.Display(s.Before, plan.SourceValueType, plan.ConversionContext),
                FieldTypeChangeWarnings.Display(s.After, plan.TargetValueType, plan.ConversionContext))).ToList() ?? [],
            DuplicateValues = plan.Field.IsUnique ? dryRun?.DuplicateValues ?? 0 : 0,
            ChoiceCount = dryRun?.Choices?.Choices.Count,
            BrokenFormulas = impact.BrokenFormulas.Select(b => new BrokenFormulaDto(b.TableName, b.FieldLabel, b.Message)).ToList(),
            LookupsUpdated = impact.LookupUpdates.Select(u => new DependentFieldDto(u.TableName, Label(u.Field))).ToList(),
            SummariesUpdated = impact.SummaryUpdates.Select(u => new DependentFieldDto(u.TableName, Label(u.Field))).ToList(),
            Usage = impact.Usage,
        };
    }

    private async Task<IReadOnlyList<string>> BuildWarningsAsync(FieldTypeChangePlan plan, FieldTypeChangeImpact impact, FieldTypeChangeDryRunResult? dryRun, CancellationToken ct)
    {
        // A retype keeps every flag (Unique, Required, default) and every value, so none of the generic warnings apply.
        if (plan.Check.Kind != ConversionKind.ReferenceRetype) return FieldTypeChangeWarnings.Build(plan, impact, dryRun);

        var settings = PowerBase.Application.Formulas.FormulaTypeMap.ParseReferenceSettings(plan.Field.Settings);
        string? parentName = null;
        if (_tableRepo is not null && settings?.ParentTableId is long parentId)
            parentName = (await _tableRepo.GetByIdAsync(parentId, ct))?.Name;
        var result = new List<string>();
        result.Add($"Records stay linked to {(string.IsNullOrWhiteSpace(parentName) ? "the parent table" : parentName)}.");
        if (!string.IsNullOrWhiteSpace(settings?.FormulaExpression))
            result.Add("The formula is removed. Each record keeps its current parent, and it can be picked by hand again.");
        return result;
    }

    /// <summary>The confirm popup's warning for Change Type → Lookup (spec §5.3).</summary>
    public static string LookupWarning(string valueField, string parentTable) =>
        $"Changing this field to a lookup replaces its values with each record's {valueField} from the {parentTable} table, and the field "
        + "can no longer be edited. Its current values can't be brought back.";

    public const string LookupWritersWarning = "Forms, rules, imports and flows that fill in this field will no longer change it.";

    private static IReadOnlyList<string> WithLookupWarning(IReadOnlyList<string> warnings, string? lookupWarning, FieldTypeChangeImpact impact)
    {
        if (lookupWarning is null) return warnings;
        var result = new List<string> { lookupWarning };
        if (impact.Usage is { } u && (u.Forms.Count > 0 || u.FormRules.Count > 0 || u.OtherItems.Count > 0))
            result.Add(LookupWritersWarning);
        result.AddRange(warnings);
        return result;
    }

    private LookupTargetBuilder LookupBuilder() => new(
        _relRepo ?? throw new InvalidOperationException("A relationship repository is required to preview a change to a lookup."),
        _tableRepo ?? throw new InvalidOperationException("A table repository is required to preview a change to a lookup."),
        _fieldRepo ?? throw new InvalidOperationException("A field repository is required to preview a change to a lookup."));

    private static string Label(Domain.Entities.AppField f) => string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label!;
}
