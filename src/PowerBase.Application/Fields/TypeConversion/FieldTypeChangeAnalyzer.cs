using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Queries.GetFieldUsage;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Formula;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>A dependent formula that compiles today but won't after the change (it will show blank).</summary>
public sealed record BrokenFormula(string TableName, string FieldLabel, string Message);

/// <summary>A Lookup/Summary whose stored copy of the source type must follow the change.</summary>
public sealed record DependentFieldUpdate(AppField Field, string TableName, string NewSettings);

/// <summary>Everything Change Type needs to know about what depends on the field.</summary>
public sealed class FieldTypeChangeImpact
{
    public List<string> Blockers { get; } = [];
    public List<BrokenFormula> BrokenFormulas { get; } = [];
    public List<DependentFieldUpdate> LookupUpdates { get; } = [];
    public List<DependentFieldUpdate> SummaryUpdates { get; } = [];
    public FieldUsageDto? Usage { get; set; }
    /// <summary>The field is a unique key (RelationshipKeyRules): converted values that repeat block the change
    /// instead of turning Unique off.</summary>
    public bool IsUniqueLocked { get; set; }
}

/// <summary>
/// Works out, before anything is written, what a type change does to the rest of the app (spec: "Dependents"):
/// blockers (system field, relationship key, encrypted, Summary that can't aggregate the new type), dependent
/// formulas that stop compiling (same table, and child tables through lookups), the Lookup/Summary settings that
/// store the source type and must be rewritten, and the usage list (reports, forms, rules) for the warning panel.
/// Formulas are compared old-schema vs new-schema, so a formula that is already broken is never blamed on the change.
/// </summary>
public sealed class FieldTypeChangeAnalyzer
{
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IRelationshipRepository _relRepo;
    private readonly FormulaEngine _engine;
    private readonly IFieldColumnConversionService? _columns;

    public FieldTypeChangeAnalyzer(
        IAppFieldRepository fieldRepo, IAppTableRepository tableRepo, IRelationshipRepository relRepo, FormulaEngine engine,
        IFieldColumnConversionService? columns = null)
    {
        _fieldRepo = fieldRepo;
        _tableRepo = tableRepo;
        _relRepo = relRepo;
        _engine = engine;
        _columns = columns;
    }

    /// <summary>Facts about the field that limit its targets (system field, relationship key).</summary>
    public async Task<FieldConversionConstraints> GetConstraintsAsync(AppTable table, AppField field, CancellationToken ct)
    {
        var relationships = await _relRepo.ListByTableAsync(table.Id, ct);
        var isKey = relationships.Any(r =>
            (r.ParentTableId == table.Id && table.KeyFieldId == field.Id) || r.DisplayKeyFieldId == field.Id);
        var isUniqueLocked = field.IsUnique && RelationshipKeyRules.IsUniqueLocked(table, field, relationships);
        var baseline = new FieldConversionConstraints(field.IsSystem, isKey, isUniqueLocked);
        var tableFields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        var facts = await RelationshipFieldFacts.ApplyAsync(baseline, table, field, tableFields, _relRepo, _tableRepo, _fieldRepo, ct);
        // Change Type → Lookup: whether the field's table has a same-type parent field to look up (regular fields only).
        return await LookupTargetSources.ApplyAsync(facts, table, field, _relRepo, _tableRepo, _fieldRepo, ct);
    }

    /// <summary>Why a unique key can't take the change: its converted values would repeat. Null when they don't.</summary>
    public static string? KeyDuplicatesBlocker(AppField field, int duplicateValues) =>
        duplicateValues > 0
            ? $"'{(string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label)}' is a key and must stay unique, but " +
              $"{duplicateValues} converted value(s) would repeat. Fix the duplicates or change the key first."
            : null;

    public async Task<FieldTypeChangeImpact> AnalyzeAsync(
        App app, AppTable table, AppField field, IReadOnlyList<AppField> tableFields,
        string targetTypeCode, string? newSettings, CancellationToken ct)
    {
        var impact = new FieldTypeChangeImpact();

        var constraints = await GetConstraintsAsync(table, field, ct);
        impact.IsUniqueLocked = constraints.IsUniqueLocked;
        var check = FieldTypeConversionMatrix.Check(field.TypeCode, targetTypeCode, constraints);
        if (!check.IsAllowed) impact.Blockers.Add(check.BlockedReason!);

        // Encrypted fields (encrypted app, or the field's own Encrypted setting) are converted too: values are decrypted,
        // converted and re-encrypted by FieldColumnConversionService. Only SQL Always Encrypted tenants are refused, here,
        // so the preview shows why and nothing starts.
        // A Lookup / Summary / Report Link has no column (like a formula), so only the new type can store ciphertext: it is
        // checked as a column-less field, not by its own type code (which isn't on the encryption-exempt list).
        if (check.IsAllowed && check.Kind is not (ConversionKind.FormulaToFormula or ConversionKind.ComputedToFormula or ConversionKind.ToReportLink or ConversionKind.ToLookup) && _columns is not null
            && await _columns.GetEncryptionBlockerAsync(table, AsEncryptionProbe(field, constraints), targetTypeCode, ct) is { } encryptionBlocker)
            impact.Blockers.Add(encryptionBlocker);

        try
        {
            await SummaryDependencyGuard.EnsureTypeChangeKeepsSummariesValidAsync(field, targetTypeCode, _relRepo, _tableRepo, _fieldRepo, ct);
        }
        catch (ConflictException ex)
        {
            impact.Blockers.Add(ex.Message);
        }

        // A Lookup used as the reference field of another relationship (or the field it shows) keeps a type that suits that key.
        if (await Relationships.LookupAsReference.FindTypeChangeProblemAsync(table, field, targetTypeCode, _relRepo, _tableRepo, _fieldRepo, ct) is { } lookupReferenceBlocker)
            impact.Blockers.Add(lookupReferenceBlocker);

        var asNew = WithType(field, targetTypeCode, newSettings);

        // Formulas on the field's own table (and the field itself when it stays a formula).
        CollectBrokenFormulas(table, tableFields, Replace(tableFields, asNew), impact, selfId: field.Id);

        // Lookups (and lookup chains) carrying the field into child tables, then the formulas reading them. They store the chain's root
        // type: for a field becoming a lookup, the type of the parent field it will show (its new SourceTypeCode).
        var newLookup = check.Kind == ConversionKind.ToLookup ? FormulaTypeMap.ParseLookupSettings(newSettings) : null;
        await CollectLookupUpdatesAsync(table, field.Fid, newLookup?.SourceTypeCode ?? targetTypeCode, impact, depth: 1, ct);
        foreach (var group in impact.LookupUpdates.GroupBy(u => u.Field.AppTableId))
        {
            var childTable = await _tableRepo.GetByIdAsync(group.Key, ct);
            var childFields = await _fieldRepo.ListByTableAsync(group.Key, ct);
            var updated = childFields.Select(f => group.FirstOrDefault(u => u.Field.Id == f.Id) is { } u ? WithType(f, f.TypeCode, u.NewSettings) : f).ToList();
            CollectBrokenFormulas(childTable, childFields, updated, impact, selfId: null);
        }

        await CollectSummaryUpdatesAsync(table, field, targetTypeCode, impact, ct);

        // A Report Link has no column or value type, so nothing can read it: lookups and summaries over the field would break.
        // (Also a linked Reference unlinking into one: its value was readable by lookups and summaries just the same.)
        if (check.IsAllowed && (check.Kind == ConversionKind.ToReportLink || targetTypeCode == FieldTypeConversionMatrix.ReportLinkTypeCode))
        {
            if (impact.LookupUpdates.Count > 0)
                impact.Blockers.Add($"{impact.LookupUpdates.Count} lookup(s) read this field: change or remove them before it becomes a Report Link.");
            // SummaryDependencyGuard may already have named these summaries.
            if (impact.SummaryUpdates.Count > 0 && !impact.Blockers.Any(b => b.Contains("summary field(s)")))
                impact.Blockers.Add($"{impact.SummaryUpdates.Count} summary field(s) summarise this field: change or remove them before it becomes a Report Link.");
        }

        if (check.Kind == ConversionKind.ToLookup)
            await AddToLookupBlockersAsync(table, field, asNew, impact, ct);

        if (field.Fid is int fid)
            impact.Usage = await _fieldRepo.GetFieldUsageAsync(table.Id, field.Id, fid, table.AppId, ct);

        return impact;
    }

    /// <summary>Change Type → Lookup (spec 2026-12-09 §5.5): a Report Link matching on the field, or lookups reading it that would make
    /// a lookup chain longer than <see cref="LookupChain.MaxLength"/>, block the change.</summary>
    private async Task AddToLookupBlockersAsync(AppTable table, AppField field, AppField asLookup, FieldTypeChangeImpact impact, CancellationToken ct)
    {
        if (field.Fid is not int fid) return;

        var reportLinks = 0;
        foreach (var t in await _tableRepo.ListByAppAsync(table.AppId, ct))
            foreach (var f in await _fieldRepo.ListByTableAsync(t.Id, ct))
            {
                if (f.IsDeleted || f.TypeCode != FieldTypeConversionMatrix.ReportLinkTypeCode || f.Id == field.Id) continue;
                var s = FormulaTypeMap.ParseReportLinkSettings(f.Settings);
                if (s is null) continue;
                var matchesOwn = f.AppTableId == table.Id && s.SourceFid == fid;
                var matchesTarget = s.TargetFid == fid
                                    && Guid.TryParse(s.TargetTablePublicId, out var targetTable) && targetTable == table.PublicId;
                if (matchesOwn || matchesTarget) reportLinks++;
            }
        if (reportLinks > 0)
            impact.Blockers.Add($"{reportLinks} report link(s) match on this field: change them before it becomes a lookup.");

        var below = await DeepestLookupBelowAsync(table, fid, depth: 1, ct);
        if (below == 0) return;
        var (_, ownLength) = await LookupChain.ResolveAsync(asLookup, _fieldRepo, ct);
        if (ownLength + below > LookupChain.MaxLength)
            impact.Blockers.Add($"Lookups read this field {below} level(s) down; as a lookup it would make a lookup chain longer than "
                                + $"{LookupChain.MaxLength}. Remove those lookups first.");
    }

    /// <summary>How many levels of lookups read <paramref name="sourceFid"/> on <paramref name="sourceTable"/> (0 when none), as
    /// <see cref="CollectLookupUpdatesAsync"/> walks them.</summary>
    private async Task<int> DeepestLookupBelowAsync(AppTable sourceTable, int sourceFid, int depth, CancellationToken ct)
    {
        if (depth > LookupChain.MaxLength + 1) return 0;
        var deepest = 0;
        foreach (var rel in await _relRepo.ListByParentTableAsync(sourceTable.Id, ct))
        {
            var childTable = await _tableRepo.GetByIdAsync(rel.ChildTableId, ct);
            foreach (var lookup in await _fieldRepo.ListByTableAsync(rel.ChildTableId, ct))
            {
                if (!SummaryLookupSources.IsLookup(lookup) || lookup.Fid is not int lookupFid) continue;
                var ls = FormulaTypeMap.ParseLookupSettings(lookup.Settings);
                if (ls is null || ls.SourceTableId != sourceTable.Id || ls.SourceFid != sourceFid) continue;
                deepest = Math.Max(deepest, 1 + await DeepestLookupBelowAsync(childTable, lookupFid, depth + 1, ct));
            }
        }
        return deepest;
    }

    private void CollectBrokenFormulas(
        AppTable table, IReadOnlyList<AppField> before, IReadOnlyList<AppField> after, FieldTypeChangeImpact impact, long? selfId)
    {
        var oldSchema = new AppFieldSchema(before);
        var newSchema = new AppFieldSchema(after);
        foreach (var newField in after)
        {
            if (!FormulaTypeMap.IsFormulaComputed(newField.TypeCode, newField.Settings)) continue;
            if (FormulaTypeMap.ExpressionAndType(newField.TypeCode, newField.Settings) is not { } next) continue;

            var compiledNew = _engine.Compile(next.Expression, newSchema, next.Type);
            if (!compiledNew.HasErrors) continue;

            // A formula that was already broken (or is the converted field itself, whose expression is
            // re-typed) is only reported when the change is what breaks it.
            var oldField = before.FirstOrDefault(f => f.Id == newField.Id);
            if (newField.Id != selfId && oldField is not null
                && FormulaTypeMap.ExpressionAndType(oldField.TypeCode, oldField.Settings) is { } prev
                && _engine.Compile(prev.Expression, oldSchema, prev.Type).HasErrors)
                continue;

            var message = compiledNew.Diagnostics.FirstOrDefault(d => d.Severity == PowerBase.Formula.Diagnostics.FormulaSeverity.Error)?.Message
                          ?? "The formula no longer compiles.";
            impact.BrokenFormulas.Add(new BrokenFormula(table.Name, Display(newField), message));
        }
    }

    /// <summary>Lookups store the root source type (LookupChain) — direct lookups of the field and lookups of
    /// those lookups (up to <see cref="LookupChain.MaxLength"/> deep) all get the new type.</summary>
    private async Task CollectLookupUpdatesAsync(
        AppTable sourceTable, int? sourceFid, string targetTypeCode, FieldTypeChangeImpact impact, int depth, CancellationToken ct)
    {
        if (sourceFid is null || depth > LookupChain.MaxLength) return;

        foreach (var rel in await _relRepo.ListByParentTableAsync(sourceTable.Id, ct))
        {
            var childTable = await _tableRepo.GetByIdAsync(rel.ChildTableId, ct);
            foreach (var lookup in await _fieldRepo.ListByTableAsync(rel.ChildTableId, ct))
            {
                if (!SummaryLookupSources.IsLookup(lookup)) continue;
                var ls = FormulaTypeMap.ParseLookupSettings(lookup.Settings);
                if (ls is null || ls.SourceTableId != sourceTable.Id || ls.SourceFid != sourceFid) continue;
                if (impact.LookupUpdates.Any(u => u.Field.Id == lookup.Id)) continue;

                impact.LookupUpdates.Add(new DependentFieldUpdate(lookup, childTable.Name,
                    FieldTypeChangeSettings.SetProperty(lookup.Settings, "sourceTypeCode", targetTypeCode)));
                await CollectLookupUpdatesAsync(childTable, lookup.Fid, targetTypeCode, impact, depth + 1, ct);
            }
        }
    }

    /// <summary>Summaries over the field keep a copy of its type (SummarySettings.TargetTypeCode). Ones that can't
    /// aggregate the new type were already reported as blockers by SummaryDependencyGuard.</summary>
    private async Task CollectSummaryUpdatesAsync(
        AppTable table, AppField field, string targetTypeCode, FieldTypeChangeImpact impact, CancellationToken ct)
    {
        if (field.Fid is not int fid) return;
        foreach (var rel in await _relRepo.ListByChildTableAsync(table.Id, ct))
        {
            AppTable? parentTable = null;
            foreach (var summary in await _fieldRepo.ListByTableAsync(rel.ParentTableId, ct))
            {
                if (summary.TypeCode != nameof(Domain.Enums.FieldTypeCode.Summary)) continue;
                var s = FormulaTypeMap.ParseSummarySettings(summary.Settings);
                if (s is null || s.TargetFid != fid || s.ChildTableId != table.Id || s.ReferenceFid != rel.ReferenceFid) continue;
                parentTable ??= await _tableRepo.GetByIdAsync(rel.ParentTableId, ct);
                impact.SummaryUpdates.Add(new DependentFieldUpdate(summary, parentTable.Name,
                    FieldTypeChangeSettings.SetProperty(summary.Settings, "targetTypeCode", targetTypeCode)));
            }
        }
    }

    /// <summary>The field as the encryption check should see its current storage: a computed relationship field as a
    /// column-less "Formula" (exempt from encryption), every other field as it is.</summary>
    private static AppField AsEncryptionProbe(AppField field, FieldConversionConstraints constraints) =>
        constraints.Role is RelationshipRole.Lookup or RelationshipRole.Summary or RelationshipRole.ReportLink
            ? new AppField
            {
                Id = field.Id, PublicId = field.PublicId, AppTableId = field.AppTableId, Fid = field.Fid, Name = field.Name, Label = field.Label,
                TypeCode = "Formula", IsSystem = field.IsSystem, IsEncrypted = field.IsEncrypted,
            }
            : field;

    private static AppField WithType(AppField f, string typeCode, string? settings) => new()
    {
        Id = f.Id, PublicId = f.PublicId, AppTableId = f.AppTableId, Fid = f.Fid, Name = f.Name, Label = f.Label,
        TypeCode = typeCode, Settings = settings, IsSystem = f.IsSystem,
    };

    private static List<AppField> Replace(IReadOnlyList<AppField> fields, AppField replacement) =>
        fields.Select(f => f.Id == replacement.Id ? replacement : f).ToList();

    private static string Display(AppField f) => string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label!;
}
