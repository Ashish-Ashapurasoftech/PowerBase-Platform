using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;
using PowerBase.Formula.Types;

namespace PowerBase.Application.Relationships.Commands.UpdateReferenceFormula;

/// <summary>Make a Reference calculated by a formula. <paramref name="TargetTypeCode"/> is the chosen formula type
/// (Formula_Number / Formula_Text / Formula_Date / Formula_DateTime); null keeps the saved type while it still fits the parent key, else uses the key's own type.</summary>
public record UpdateReferenceFormulaCommand(Guid TablePublicId, Guid FieldPublicId, string? Expression, string? CommitMessage = null, string? TargetTypeCode = null);

/// <summary>What the switch did: whether the Reference is calculated now, and how many records had their parent changed by it.</summary>
public sealed record UpdateReferenceFormulaResult(bool IsCalculated, int RecordsChanged);

/// <summary>
/// Turns a Reference calculated by a formula: the formula is checked (it must compile to the chosen type, which must fit
/// the parent's key, and read only the record's own stored fields), saved on the Reference, and every record gets the
/// parent its formula points at — replacing what was picked, which is why the screen asks first. A record whose formula
/// finds no parent is left with none. Going back to a normal Reference is Change Type to a regular type, not this.
/// Recorded as a field version. A second run with the same formula changes nothing.
/// </summary>
public class UpdateReferenceFormulaCommandHandler
{
    private const string ToFormulaMessage = "Reference is now calculated by a formula";

    private readonly IRelationshipRepository _relRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly FormulaEngine _engine;
    private readonly FieldVersionService _versionService;
    private readonly ITenantUnitOfWork _uow;
    private readonly IAuditRepository _auditRepo;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly IMessagePublisher? _publisher;
    private readonly IQueryContext? _queryContext;
    private readonly ISearchFieldJobs? _fieldJobs;
    private readonly IUserRepository? _userRepo;
    private readonly IAppUserRepository? _appUserRepo;
    private readonly RelationshipFieldFactory? _fieldFactory;
    private readonly IAppRepository? _appRepo;
    private readonly ReferenceLinkConverter? _linkConverter;

    public UpdateReferenceFormulaCommandHandler(
        IRelationshipRepository relRepo,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        FormulaEngine engine,
        FieldVersionService versionService,
        ITenantUnitOfWork uow,
        IAuditRepository auditRepo,
        IFieldReferenceIndexer? refIndexer = null,
        IMessagePublisher? publisher = null,
        IQueryContext? queryContext = null,
        ISearchFieldJobs? fieldJobs = null,
        IUserRepository? userRepo = null,
        IAppUserRepository? appUserRepo = null,
        RelationshipFieldFactory? fieldFactory = null,
        IAppRepository? appRepo = null,
        ReferenceLinkConverter? linkConverter = null)
    {
        _linkConverter = linkConverter;
        _fieldFactory = fieldFactory;
        _appRepo = appRepo;
        _relRepo = relRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _engine = engine;
        _versionService = versionService;
        _uow = uow;
        _auditRepo = auditRepo;
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _publisher = publisher;
        _queryContext = queryContext;
        _fieldJobs = fieldJobs;
        _userRepo = userRepo;
        _appUserRepo = appUserRepo;
    }

    public async Task<UpdateReferenceFormulaResult> HandleAsync(UpdateReferenceFormulaCommand command, CancellationToken ct = default)
    {
        var table = await _tableRepo.GetByPublicIdAsync(command.TablePublicId, ct);
        var field = await _fieldRepo.GetByPublicIdAsync(command.FieldPublicId, ct);
        if (field is null || field.IsDeleted || field.AppTableId != table.Id)
            throw new NotFoundException("Reference field", command.FieldPublicId);

        // A relationship's reference field that Change Type made a formula that doesn't fit the key (unlinked): saving a formula of a
        // type that fits makes it a calculated Reference again. Any other field that isn't a Reference has no parent to work out.
        Relationship? unlinkedRel = null;
        if (field.TypeCode != "Reference")
        {
            if (FieldTypeConversionMatrix.IsFormula(field.TypeCode))
                unlinkedRel = (await _relRepo.ListByChildTableAsync(table.Id, ct)).FirstOrDefault(r => !r.IsDeleted && r.ReferenceFieldId == field.Id);
            if (unlinkedRel is null) throw new NotFoundException("Reference field", command.FieldPublicId);
        }

        // An unlinked field gets back the Reference settings it kept (dropdown filter, its "(original)" field, …).
        var settings = unlinkedRel is not null
            ? UnlinkedReferenceSettings.Read(field.Settings) ?? new ReferenceSettings()
            : FormulaTypeMap.ParseReferenceSettings(field.Settings) ?? throw Invalid("fieldId", "This reference field has no relationship.");
        if (unlinkedRel is not null)
        {
            settings.RelationshipId = unlinkedRel.Id;
            settings.ParentTableId = unlinkedRel.ParentTableId;
            settings.FormulaExpression = null;
            settings.FormulaResultType = null;
            settings.SourceLookupFid = null;
            settings.ResultTypeCode = null;   // shown as the formula's type (set below)
        }
        var rel = unlinkedRel ?? (settings.RelationshipId is long relId ? await _relRepo.GetByIdAsync(relId, ct) : null);
        if (rel is null || settings.ParentTableId is null)
            throw Invalid("fieldId", "This reference field has no relationship.");
        // Made from a Lookup: its parent comes from that Lookup's value, so it can't take a formula as well.
        if (settings.SourceLookupFid is not null)
            throw Invalid("fieldId", "This reference is worked out from a lookup field, so it can't have a formula.");

        var wasCalculated = !string.IsNullOrWhiteSpace(settings.FormulaExpression);
        var expression = command.Expression?.Trim();
        if (string.IsNullOrWhiteSpace(expression))
            throw Invalid("expression", "Write a formula. To pick the parent by hand again, change the field to a regular type with Change Type.");

        var childFields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        var parent = await _tableRepo.GetByIdAsync(rel.ParentTableId, ct);
        var parentFields = await _fieldRepo.ListByTableAsync(parent.Id, ct);
        var key = KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields);
        var expected = key is null || key.Fid == 3
            ? FormulaType.Number
            : FormulaTypeMap.FieldType(key.TypeCode, key.Settings) ?? FormulaType.Text;

        var keyType = key is null || key.Fid == 3 ? "Number" : FieldValueTypes.Of(key) ?? key.TypeCode;
        if (string.IsNullOrWhiteSpace(command.TargetTypeCode))
        {
            // No type chosen: keep the type saved earlier while it still fits the key (the key may have changed since).
            if (settings.FormulaResultType is { Length: > 0 } saved
                && ReferenceTypeFit.Fits(keyType == "RecordId" ? "Number" : keyType, "Formula_" + saved)
                && Enum.TryParse<FormulaType>(saved, out var kept)
                && kept is (FormulaType.Number or FormulaType.Text or FormulaType.Date or FormulaType.DateTime))
                expected = kept;
        }
        else
        {
            var target = command.TargetTypeCode;
            if (!target.StartsWith("Formula_", StringComparison.Ordinal)
                || !ReferenceTypeFit.Fits(keyType == "RecordId" ? "Number" : keyType, target)
                || !Enum.TryParse<FormulaType>(target["Formula_".Length..], out var chosen)
                || chosen is not (FormulaType.Number or FormulaType.Text or FormulaType.Date or FormulaType.DateTime))
                throw Invalid("targetTypeCode", "This formula type doesn't fit the parent's key.");
            expected = chosen;
        }

        // Stored by field id, so a later rename of a field it reads can't break it (see FormulaCanonicalizer).
        var stored = new FormulaCanonicalizer(childFields).ToStored(expression);
        if (wasCalculated && string.Equals(settings.FormulaExpression, stored, StringComparison.Ordinal)
            && string.Equals(settings.FormulaResultType, expected.ToString(), StringComparison.Ordinal)
            && (_fieldFactory is null || CalculatedReferenceResolver.OriginalFieldOf(settings, childFields) is not null))
            return new UpdateReferenceFormulaResult(true, 0);   // nothing changed (a Reference made before it kept its "(original)" field gets one now)

        var aliasSchema = await AppTableAliasSchema.BuildAsync(_tableRepo, table.AppId, ct);
        var problem = CalculatedReferenceResolver.FindProblem(_engine, childFields, field, stored, expected, aliasSchema);
        if (problem is not null) throw Invalid("expression", problem);

        settings.FormulaExpression = stored;
        settings.FormulaResultType = expected.ToString();
        settings.ResultTypeCode ??= expected.ToString();   // an unlinked field linking again is shown as the formula's type

        // Every record's parent, worked out before anything is saved: a formula that fails here leaves the field as it was.
        var rows = await _recordRepo.ListAllRowsDecryptedAsync(table, childFields, ct);
        var keyTexts = new Dictionary<long, string>();
        // The formula's "today" is the app's: its zone goes with the filters the formula's lookups run.
        var appZone = _appRepo is null ? null : PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc((await _appRepo.GetByIdAsync(table.AppId, ct))?.TimeZoneId);
        var parentIdByRow = await CalculatedReferenceResolver.ResolveRowsAsync(
            table, childFields, settings, rows, _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, ct,
            _userRepo is null ? null : new ReferenceFilterUsers(_userRepo, _appUserRepo, TimeZone: appZone), keyTexts);

        // An unlinked formula field becomes a Reference first (TypeCode, BIGINT column, empty formula — what Change Type to this
        // formula type would make, so a failure past this point leaves a valid state); the formula is then saved as for any Reference.
        // Everything that can refuse (the formula, its type, every record's parent) was checked above, before anything is written.
        if (unlinkedRel is not null)
        {
            var converter = _linkConverter
                ?? throw new InvalidOperationException("A reference link converter is required to link an unlinked reference field again.");
            var linked = await converter.ToEmptyFormulaAsync(table, field, unlinkedRel, "Formula_" + expected, ct);
            field.TypeCode = "Reference";
            field.FieldTypeId = linked.Metadata.FieldTypeId;
            field.Settings = linked.Metadata.Settings;
        }

        // The hidden "(original)" field keeps the formula's value while no parent has it (shown in the grid; the re-link job
        // links the record once such a parent is added). A Reference converted earlier may already have one.
        var original = CalculatedReferenceResolver.OriginalFieldOf(settings, childFields);
        if (original is null && _fieldFactory is not null)
        {
            var appEncrypted = _appRepo is not null && (await _appRepo.GetByIdAsync(table.AppId, ct))?.IsEncrypted == true;
            original = await _fieldFactory.CreateAsync(table, "Text", $"{field.Label ?? field.Name} (original)", false,
                new Dictionary<string, bool>(), ct, isEncrypted: appEncrypted, hidden: true);
            settings.OriginalFid = original.Fid;
        }

        await SaveAsync(table, field, settings, command.CommitMessage ?? ToFormulaMessage, ct);
        var changed = await _recordRepo.SetReferenceColumnAsync(table, field, parentIdByRow, ct);
        await CalculatedReferenceResolver.WriteOriginalsAsync(table, original, parentIdByRow, keyTexts, _recordRepo, ct);

        // The column was rewritten with a set-based UPDATE, which no record write saw: push the field to the index again.
        if (changed > 0)
            await PowerBase.Application.Search.SearchFieldReindex.RequestAsync(_publisher, _queryContext, table, field, ct, _fieldJobs);
        await ReindexAsync(field, rel, ct);
        await AuditAsync(table, field, $"is now calculated by a formula ({changed} record(s) re-linked)", ct);
        return new UpdateReferenceFormulaResult(true, changed);
    }

    private async Task SaveAsync(AppTable table, AppField field, ReferenceSettings settings, string commitMessage, CancellationToken ct)
    {
        var newSettings = RelationshipFieldFactory.Serialize(settings);
        var before = FieldSnapshot.From(field);
        var after = before with { Settings = newSettings };

        await _uow.BeginAsync(ct);
        try
        {
            var affected = await _fieldRepo.UpdateAsync(
                field.PublicId, table.Id,
                field.Label, field.Description,
                field.IsRequired, field.DefaultValue,
                field.IsSearchable, field.IsSortable,
                field.IsFilterable, field.IsReportable, field.IsAuditable,
                field.IsUnique, field.IsEncrypted, field.IsAutoFill, newSettings, ct, _uow.Transaction);
            if (affected == 0) throw new NotFoundException("Reference field", field.PublicId);

            await _versionService.CreateVersionIfChangedAsync(
                field.Id, before, after, commitMessage,
                FieldVersionChangeType.Update, restoredFromVersion: null, _uow.Transaction!, ct);

            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }
        field.Settings = newSettings;
    }

    private async Task ReindexAsync(AppField field, Relationship rel, CancellationToken ct)
    {
        await _refIndexer.ReindexFieldAsync(field.PublicId, ct);
        await _refIndexer.ReindexRelationshipAsync(rel.PublicId, ct);
    }

    private Task AuditAsync(AppTable table, AppField field, string what, CancellationToken ct) =>
        _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, field.PublicId.ToString(),
            $"Reference field '{(string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label)}' on {table.Name} {what}",
            appId: table.AppId, ct: ct, tableId: table.Id);

    private static ValidationException Invalid(string key, string message) =>
        new(new Dictionary<string, string[]> { [key] = [message] });
}
