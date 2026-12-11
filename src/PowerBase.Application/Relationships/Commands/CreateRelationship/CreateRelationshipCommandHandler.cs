using System.Text.Json;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula.Binding;

namespace PowerBase.Application.Relationships.Commands.CreateRelationship;

public class CreateRelationshipCommandHandler
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IFieldTypeRepository _fieldTypeRepo;
    private readonly IRelationshipRepository _relRepo;
    private readonly RelationshipFieldFactory _fieldFactory;
    private readonly IAuditRepository _auditRepo;
    private readonly IAppRepository _appRepo;
    private readonly ISchemaEngineService _schemaEngine;
    private readonly IRecordRepository _recordRepo;
    private readonly PowerBase.Application.Formulas.IFormulaProjector _formulaProjector;
    private readonly IRelationalProjector _relationalProjector;
    private readonly IMessagePublisher? _publisher;
    private readonly ISearchFieldJobs? _fieldJobs;
    private readonly IQueryContext? _queryContext;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly PowerBase.Formula.FormulaEngine _engine;

    public CreateRelationshipCommandHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IFieldTypeRepository fieldTypeRepo,
        IRelationshipRepository relRepo,
        RelationshipFieldFactory fieldFactory,
        IAuditRepository auditRepo,
        IAppRepository appRepo,
        ISchemaEngineService schemaEngine,
        IRecordRepository recordRepo,
        PowerBase.Application.Formulas.IFormulaProjector formulaProjector,
        IRelationalProjector relationalProjector,
        IMessagePublisher? publisher = null,
        IQueryContext? queryContext = null,
        ISearchFieldJobs? fieldJobs = null,
        IFieldReferenceIndexer? refIndexer = null,
        PowerBase.Formula.FormulaEngine? engine = null)
    {
        _engine = engine ?? new PowerBase.Formula.FormulaEngine();
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _publisher = publisher;
        _fieldJobs = fieldJobs;
        _queryContext = queryContext;
        _schemaEngine = schemaEngine;
        _recordRepo = recordRepo;
        _formulaProjector = formulaProjector;
        _relationalProjector = relationalProjector;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _fieldTypeRepo = fieldTypeRepo;
        _relRepo = relRepo;
        _fieldFactory = fieldFactory;
        _auditRepo = auditRepo;
        _appRepo = appRepo;
    }

    public async Task<RelationshipDto> HandleAsync(CreateRelationshipCommand command, CancellationToken ct = default)
    {
        // A relationship is built in many writes (fields, the relationship row, settings, lookups, summaries, links), not one
        // transaction. When one of them fails, what was already written is taken back, so a failed create never leaves a
        // half-built relationship behind (e.g. a new reference field with no relationship).
        var undo = new CreateUndo();
        try
        {
            return await HandleCoreAsync(command, undo, ct);
        }
        catch (Exception ex)
        {
            await RollbackAsync(undo, ex);
            throw;
        }
    }

    private async Task<RelationshipDto> HandleCoreAsync(CreateRelationshipCommand command, CreateUndo undo, CancellationToken ct)
    {
        // A label is only required when we're creating a brand-new reference field. When reusing an existing
        // child field (ReferenceFieldFid set) the field already has one.
        if (command.ReferenceFieldFid is null && string.IsNullOrWhiteSpace(command.ReferenceFieldLabel))
            throw new ValidationException(new Dictionary<string, string[]> { ["referenceFieldLabel"] = ["Reference field label is required."] });

        var parent = await _tableRepo.GetByPublicIdAsync(command.ParentTablePublicId, ct);
        var child = await _tableRepo.GetByPublicIdAsync(command.ChildTablePublicId, ct);
        if (parent.AppId != child.AppId)
            throw new ValidationException(new Dictionary<string, string[]> { ["tables"] = ["Both tables must belong to the same app."] });
        undo.Child = child;
        undo.Parent = parent;

        var parentFields = await _fieldRepo.ListByTableAsync(parent.Id, ct);
        var childFields = await _fieldRepo.ListByTableAsync(child.Id, ct);

        // Validate every summary spec up front — before any field is created — so a bad
        // function/target combination can't leave a half-built relationship behind. Function names
        // are normalized to their canonical casing here, and that normalized list is what's stored.
        var summaries = new List<CreateSummarySpec>(command.Summaries.Count);
        App? app = command.Summaries.Count > 0 ? await _appRepo.GetByIdAsync(parent.AppId, ct) : null;
        // A summary may read a child's lookup through its source field; without the map a lookup target is always refused.
        var lookupSources = command.Summaries.Count > 0 ? await SummaryLookupSources.LoadAsync(childFields, _fieldRepo, ct) : null;
        // A child Reference summarized is read as the key its parent shows (ReferenceKeys).
        var referenceKeys = command.Summaries.Count > 0
            ? await ReferenceKeys.LoadAsync(child.Id, childFields, _relRepo, _tableRepo, _fieldRepo, ct)
            : null;
        foreach (var spec in command.Summaries)
        {
            var function = SummaryFunctions.Normalize(spec.Function)
                ?? throw new ValidationException(new Dictionary<string, string[]> { ["summaries"] = [$"Unknown summary function '{spec.Function}'."] });
            var target = spec.TargetFid.HasValue ? childFields.FirstOrDefault(f => f.Fid == spec.TargetFid) : null;
            SummaryTargetValidator.Validate(function, spec.TargetFid, target, spec.TargetSubField, lookupSources: lookupSources, referenceKeys: referenceKeys);

            // An existing field reused as the reference keeps its own encryption flag; a brand-new
            // reference is encrypted exactly when the app is (covered by the app check).
            var encryptionProblem = command.ReferenceFieldFid is int refFid
                ? SummaryEncryptionGuard.FindProblem(app!, childFields, refFid, spec.TargetFid, null, null)
                : SummaryEncryptionGuard.FindProblem(app!, childFields, spec.TargetFid, null, null);
            if (encryptionProblem is not null)
                throw new ValidationException(new Dictionary<string, string[]> { ["summaries"] = [encryptionProblem] });

            summaries.Add(spec with { Function = function });
        }

        // Resolve the per-relationship display key: find the parent field matching DisplayKeyFieldFid.
        // Only uniqueness is required — any field type is eligible as a display key override (this is
        // a lighter-weight, per-relationship display choice, not the table-wide Set Key feature, so it
        // isn't restricted to Set Key's scalar-type allowlist).
        long? displayKeyFieldId = null;
        int? displayKeyFid = null;
        if (command.DisplayKeyFieldFid is int dkFid && dkFid != 3 /* 3 = Record ID# = standard */)
        {
            var dkField = parentFields.FirstOrDefault(f => f.Fid == dkFid)
                ?? throw new ValidationException(new Dictionary<string, string[]> { ["displayKeyFieldFid"] = [$"Field {dkFid} not found on the parent table."] });
            if (!dkField.IsUnique)
                throw new ValidationException(new Dictionary<string, string[]> { ["displayKeyFieldFid"] = ["The display key field must be unique across all parent records."] });
            displayKeyFieldId = dkField.Id;
            displayKeyFid = dkFid;
        }

        // 1. Reference field on the child (physical FK column). Settings get the relationship id after creation.
        //    Two paths: create a brand-new Reference field, or convert an existing child field in place.
        AppField refField;
        string? conversionWarning = null;
        int? originalFid = null;
        string? originalTypeCode = null, originalSettings = null;
        // A Formula field made the reference stays calculated: its expression moves into the Reference's settings and
        // decides the parent on every save, instead of being evaluated once and thrown away.
        string? calculatedExpression = null, calculatedResultType = null, calculatedProblem = null;
        // The type the Reference is shown as (ReferenceSettings.ResultTypeCode): a new field takes the parent key's
        // type, an existing child field keeps its own.
        string referenceResultTypeCode;
        var referenceIsExistingField = command.ReferenceFieldFid is not null;
        // A child Lookup picked as the reference stays a Lookup: the relationship gets a hidden calculated Reference that works the
        // parent out from the Lookup's value (Quickbase's lookup used as a reference field). See LookupAsReference.
        AppField? sourceLookup = command.ReferenceFieldFid is int pickedFid
            ? childFields.FirstOrDefault(f => f.Fid == pickedFid && f.TypeCode == FieldTypeCodeNames.Lookup && !f.IsDeleted)
            : null;
        if (sourceLookup is not null)
        {
            var keyField = KeyFieldResolver.ResolveDisplayKey(new Relationship { DisplayKeyFieldId = displayKeyFieldId }, parent, parentFields);
            var keyTypeCode = keyField is null || keyField.Fid == 3 ? nameof(Domain.Enums.FieldTypeCode.Number) : keyField.TypeCode;
            if (await LookupAsReference.FindProblemAsync(sourceLookup, childFields, keyTypeCode, _fieldRepo, ct) is { } lookupProblem)
                throw new ValidationException(new Dictionary<string, string[]> { ["referenceFieldFid"] = [lookupProblem] });

            referenceResultTypeCode = LookupAsReference.ValueTypeCode(sourceLookup) ?? keyTypeCode;
            refField = await _fieldFactory.CreateAsync(
                child, FieldTypeCodeNames.Reference, $"{sourceLookup.Label ?? sourceLookup.Name} (reference)", false,
                new ReferenceSettings { ParentTableId = parent.Id, SourceLookupFid = sourceLookup.Fid }, ct, hidden: true);
            undo.Created(child, refField);
            // Created for the relationship: deleting the relationship deletes it (the Lookup is left as it was).
            referenceIsExistingField = false;
        }
        else if (!referenceIsExistingField)
        {
            referenceResultTypeCode = FieldValueTypes.ForNewReference(KeyFieldResolver.ResolveDisplayKey(
                new Relationship { DisplayKeyFieldId = displayKeyFieldId }, parent, parentFields));
            refField = await _fieldFactory.CreateAsync(
                child, FieldTypeCodeNames.Reference, command.ReferenceFieldLabel!.Trim(),
                command.IsReferenceRequired,
                new ReferenceSettings { ParentTableId = parent.Id }, ct);
            undo.Created(child, refField);
        }
        else
        {
            var existing = childFields.FirstOrDefault(f => f.Fid == command.ReferenceFieldFid!.Value)
                ?? throw new NotFoundException("Field", command.ReferenceFieldFid!.Value);

            // Only a plain, non-system field whose type suits the parent's key field may be repurposed as the
            // reference (see ReferenceFieldCompatibility). With no Set Key / alternate key the key is Record ID#.
            var keyField = KeyFieldResolver.ResolveDisplayKey(
                new Relationship { DisplayKeyFieldId = displayKeyFieldId }, parent, parentFields);
            var keyTypeCode = keyField is null || keyField.Fid == 3
                ? nameof(Domain.Enums.FieldTypeCode.Number)
                : keyField.TypeCode;
            if (existing.IsSystem || !existing.Fid.HasValue
                || !ReferenceFieldCompatibility.IsAllowed(keyTypeCode, existing.TypeCode))
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    ["referenceFieldFid"] = [$"The reference field must be an existing, non-system field on the child table whose type matches the parent's key field ({keyTypeCode})."],
                });

            // One field is the reference of one relationship. A second request for the same field (a double click, or a retry
            // of a slow save) must not build another relationship on it.
            if ((await _relRepo.ListByChildTableAsync(child.Id, ct)).Any(r => r.ReferenceFieldId == existing.Id))
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    ["referenceFieldFid"] = ["That field is already the reference of a relationship."],
                });

            // Read before the field is turned into a Reference below.
            referenceResultTypeCode = FieldValueTypes.ForConvertedReference(existing);
            if (PowerBase.Application.Formulas.FormulaTypeMap.ExpressionAndType(existing.TypeCode, existing.Settings) is { } formula
                && !string.IsNullOrWhiteSpace(formula.Expression))
            {
                // The formula runs while a record is saved, so it can only read the record's own stored fields. One that reads
                // another calculated field can't stay a formula: it becomes a normal Reference with the parents it has today.
                var alias = await PowerBase.Application.Formulas.AppTableAliasSchema.BuildAsync(_tableRepo, child.AppId, ct);
                var problem = CalculatedReferenceResolver.FindProblem(_engine, childFields, existing, formula.Expression, formula.Type, alias);
                if (problem is null)
                {
                    calculatedExpression = formula.Expression;
                    calculatedResultType = formula.Type.ToString();
                }
                else
                {
                    calculatedProblem = $"The formula could not stay a formula, so the field is a normal reference now. {problem}";
                }
            }

            var refType = await _fieldTypeRepo.GetByCodeAsync(FieldTypeCodeNames.Reference, ct)
                ?? throw new NotFoundException("FieldType", "Reference");

            // A Number field some Summary already sums/averages can't silently become a Reference —
            // checked before anything is written, so a refusal leaves no half-built relationship.
            await SummaryDependencyGuard.EnsureTypeChangeKeepsSummariesValidAsync(
                existing, FieldTypeCodeNames.Reference, _relRepo, _tableRepo, _fieldRepo, ct);

            // A plain Number field holding Record IDs is already numeric, so that conversion is metadata-only.
            // Every other type (text, currency, date, formula…) holds the parent's human key, so each row's value
            // is translated to the parent's Record ID first (a value with no match gets a NULL reference). The field's
            // original type is remembered so deleting the relationship can put it back.
            var metadataOnly = existing.TypeCode == nameof(Domain.Enums.FieldTypeCode.Number)
                && keyTypeCode == nameof(Domain.Enums.FieldTypeCode.Number);
            undo.RememberExisting(existing);
            if (!metadataOnly)
            {
                originalTypeCode = existing.TypeCode;
                originalSettings = existing.Settings;
                var existingIsFormula = PhysicalNaming.IsComputedTypeCode(existing.TypeCode);
                (conversionWarning, originalFid) = await ConvertExistingFieldValuesAsync(child, childFields, existing, parent, keyField, refType, undo, ct);
                // A Formula got a new column (its values are derived, so taking the column back loses nothing); a stored field's
                // values were rewritten as parent Record IDs, which only the delete-relationship restore can turn back into text.
                if (existingIsFormula) undo.ExistingFormulaColumn = existing.PhysicalColumnName;
                else undo.ExistingDataConverted = true;
            }

            await _fieldRepo.UpdateFieldTypeAsync(
                existing.Id, refType.Id,
                Serialize(new ReferenceSettings
                {
                    ParentTableId = parent.Id,
                    FormulaExpression = calculatedExpression, FormulaResultType = calculatedResultType,
                    SourceLookupFid = sourceLookup?.Fid,
                }),
                command.IsReferenceRequired, ct);
            undo.ExistingTypeChanged = true;
            existing.FieldTypeId = refType.Id;
            existing.TypeCode = refType.Code;
            existing.IsRequired = command.IsReferenceRequired;
            existing.IsEncrypted = false;   // a Reference column is never encrypted
            refField = existing;
        }

        // A calculated Reference always gets its hidden "(original)" field (the conversion makes one only when some row was
        // unmatched, and never in an encrypted app). It holds the formula's value while no parent has that key: the grid shows it,
        // as Quickbase shows the formula's value, and the re-link job links the record once such a parent is added.
        if ((calculatedExpression is not null || sourceLookup is not null) && originalFid is null)
        {
            var appEncrypted = (await _appRepo.GetByIdAsync(child.AppId, ct))?.IsEncrypted == true;
            var original = await _fieldFactory.CreateAsync(child, nameof(Domain.Enums.FieldTypeCode.Text),
                $"{refField.Label ?? refField.Name} (original)", false, new Dictionary<string, bool>(), ct,
                isEncrypted: appEncrypted, hidden: true);
            undo.Created(child, original);
            originalFid = original.Fid;
        }

        // 2. Relationship row.
        var (relId, relPublicId) = await _relRepo.CreateAsync(new Relationship
        {
            AppId = child.AppId,
            ParentTableId = parent.Id,
            ChildTableId = child.Id,
            ReferenceFieldId = refField.Id,
            ReferenceFid = refField.Fid!.Value,
            ProxyFieldId = null,
            ReferenceFieldIsExisting = referenceIsExistingField,
            DisplayKeyFieldId = displayKeyFieldId,
        }, ct);
        undo.RelationshipId = relId;
        undo.RelationshipPublicId = relPublicId;

        await _fieldRepo.UpdateSettingsAsync(refField.Id,
            Serialize(new ReferenceSettings
            {
                RelationshipId = relId, ParentTableId = parent.Id, OriginalFid = originalFid,
                OriginalTypeCode = originalTypeCode, OriginalSettings = originalSettings,
                ResultTypeCode = referenceResultTypeCode,
                FormulaExpression = calculatedExpression, FormulaResultType = calculatedResultType,
                SourceLookupFid = sourceLookup?.Fid,
            }), ct);

        // Fill the calculated Reference's "(original)" field for the records it already has.
        string? originalsWarning = null;
        if (sourceLookup is not null)
        {
            // The Lookup now points at its hidden Reference, so the field list shows it as the relationship's reference field and
            // the same Lookup can't be picked for a second relationship.
            await LookupAsReference.SetUsedAsReferenceAsync(_fieldRepo, sourceLookup, refField.Fid, ct);
            undo.UsedLookup = sourceLookup;
            try
            {
                // Link the records the child already has: each one's parent is the record whose key is its Lookup value.
                var freshFields = await _fieldRepo.ListByTableAsync(child.Id, ct);
                var hiddenRef = freshFields.First(f => f.Id == refField.Id);
                var lookupSettings = PowerBase.Application.Formulas.FormulaTypeMap.ParseReferenceSettings(hiddenRef.Settings)!;
                var rows = await _recordRepo.ListAllRowsDecryptedAsync(child, freshFields, ct);
                var keyTexts = new Dictionary<long, string>();
                var parentIdByRow = await CalculatedReferenceResolver.ResolveRowsAsync(
                    child, freshFields, lookupSettings, rows, _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, ct, keyTextByRow: keyTexts);
                if (await _recordRepo.SetReferenceColumnAsync(child, hiddenRef, parentIdByRow, ct) > 0)
                    await PowerBase.Application.Search.SearchFieldReindex.RequestAsync(_publisher, _queryContext, child, hiddenRef, ct, _fieldJobs);
                await CalculatedReferenceResolver.WriteOriginalsAsync(
                    child, CalculatedReferenceResolver.OriginalFieldOf(lookupSettings, freshFields), parentIdByRow, keyTexts, _recordRepo, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                originalsWarning = "The existing records could not all be linked; each one is linked once it is saved again.";
            }
        }
        else if (calculatedExpression is not null)
        {
            try
            {
                var freshFields = await _fieldRepo.ListByTableAsync(child.Id, ct);
                var calcSettings = new ReferenceSettings
                {
                    RelationshipId = relId, ParentTableId = parent.Id, OriginalFid = originalFid,
                    FormulaExpression = calculatedExpression, FormulaResultType = calculatedResultType,
                    SourceLookupFid = sourceLookup?.Fid,
                };
                var rows = await _recordRepo.ListAllRowsDecryptedAsync(child, freshFields, ct);
                var keyTexts = new Dictionary<long, string>();
                var parentIdByRow = await CalculatedReferenceResolver.ResolveRowsAsync(
                    child, freshFields, calcSettings, rows, _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, ct, keyTextByRow: keyTexts);
                await CalculatedReferenceResolver.WriteOriginalsAsync(
                    child, CalculatedReferenceResolver.OriginalFieldOf(calcSettings, freshFields), parentIdByRow, keyTexts, _recordRepo, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                originalsWarning = "The formula values of records without a parent could not be kept; they show once each record is saved again.";
            }
        }

        // The conversion rewrote the column's values with a set-based UPDATE, which no record write saw: push the field to the
        // search index again. Done now — after the field is a Reference and the relationship exists — not inside the
        // conversion: sending that message goes through the message bus, which can be slow or retry, and until then the
        // column was already converted while the field still looked like its old type.
        if (originalTypeCode is not null)
            await PowerBase.Application.Search.SearchFieldReindex.RequestAsync(_publisher, _queryContext, child, refField, ct, _fieldJobs);

        // 3. Lookup fields on the child (first one becomes the proxy).
        var createdFields = new List<RelationshipFieldDto>
        {
            new(refField.PublicId, refField.Fid!.Value, refField.Label ?? refField.Name, "reference", "Reference") { ResultTypeCode = referenceResultTypeCode },
        };
        // Same precedence as KeyFieldResolver.ResolveDisplayKey (the just-resolved override, else the
        // parent's global Set Key, else Record ID#) — matches what GetAsync returns on a later reload.
        var parentKeyField = KeyFieldResolver.ResolveDisplayKey(
            new Relationship { DisplayKeyFieldId = displayKeyFieldId }, parent, parentFields)
            ?? parentFields.FirstOrDefault(f => f.IsSystem && f.Fid == 3)
            ?? parentFields.FirstOrDefault(f => f.Fid == 3);
        if (parentKeyField is not null)
        {
            var keyTypeCode = parentKeyField.Fid == 3 ? "Record ID#" : parentKeyField.TypeCode;
            createdFields.Add(new(parentKeyField.PublicId, parentKeyField.Fid ?? 3, parentKeyField.Label ?? parentKeyField.Name, "key", keyTypeCode));
        }
        // Only auto-append the reference to forms when it's newly created; an existing field is likely already placed.
        var childAddFids = referenceIsExistingField ? new List<int>() : new List<int> { refField.Fid!.Value };
        AppField? firstLookup = null;
        foreach (var spec in command.Lookups)
        {
            var src = parentFields.FirstOrDefault(f => f.Fid == spec.SourceFid)
                ?? throw new NotFoundException("Field", spec.SourceFid);
            ValidateSubField(spec.SourceSubField, src.TypeCode, "sourceSubField");
            var (sourceTypeCode, resultTypeCode) = await LookupChain.ResolveForNewLookupAsync(src, spec.SourceSubField, _fieldRepo, ct);
            var lookup =await _fieldFactory.CreateAsync(child, FieldTypeCodeNames.Lookup, spec.Label.Trim(), false,
                new LookupSettings
                {
                    RelationshipId = relId,
                    ReferenceFid = refField.Fid!.Value,
                    SourceTableId = parent.Id,
                    SourceFid = spec.SourceFid,
                    SourceTypeCode = sourceTypeCode,
                    ResultTypeCode = resultTypeCode,
                    SourceSubField = spec.SourceSubField,
                }, ct);
            undo.Created(child, lookup);
            firstLookup ??= lookup;
            createdFields.Add(new(lookup.PublicId, lookup.Fid!.Value, lookup.Label ?? lookup.Name, "lookup", sourceTypeCode) { ResultTypeCode = resultTypeCode });
            childAddFids.Add(lookup.Fid!.Value);
        }

        if (firstLookup is not null)
            await _relRepo.UpdateProxyFieldAsync(relId, firstLookup.Id, ct);
        await _refIndexer.ReindexRelationshipAsync(relPublicId, ct); // Usage tab: reference field, key, display label

        // 4. Summary fields on the parent.
        var parentAddFids = new List<int>();
        foreach (var spec in summaries)
        {
            var target = spec.TargetFid.HasValue ? childFields.FirstOrDefault(f => f.Fid == spec.TargetFid) : null;
            ValidateSubField(spec.TargetSubField, target?.TypeCode, "targetSubField");
            if (spec.TargetSubField is not null && spec.Function is SummaryFunctions.Sum or SummaryFunctions.Avg)
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    ["targetSubField"] = [$"'{spec.Function}' can't aggregate an address sub-field (always text); use Count, Exists, Min, or Max."],
                });
            var summary = await _fieldFactory.CreateAsync(parent, FieldTypeCodeNames.Summary, spec.Label.Trim(), false,
                new SummarySettings
                {
                    RelationshipId = relId,
                    ChildTableId = child.Id,
                    ReferenceFid = refField.Fid!.Value,
                    Function = spec.Function,
                    TargetFid = spec.TargetFid,
                    TargetTypeCode = target is null ? null : TargetKeyType(target, referenceKeys, lookupSources, spec.Function) ?? target.TypeCode,
                    ResultTypeCode = FieldValueTypes.ForSummary(spec.Function,
                        target is null ? null : TargetKeyType(target, referenceKeys, lookupSources, spec.Function) ?? FieldValueTypes.Of(target), spec.TargetSubField),
                    TargetSubField = spec.TargetSubField,
                }, ct);
            undo.Created(parent, summary);
            createdFields.Add(new(summary.PublicId, summary.Fid!.Value, summary.Name, "summary")
            {
                ResultTypeCode = PowerBase.Application.Formulas.FormulaTypeMap.ParseSummarySettings(summary.Settings)?.ResultTypeCode,
            });
            parentAddFids.Add(summary.Fid!.Value);
        }

        // 5. Auto-create a Report Link on the parent: "See {child.Name}" — navigates to filtered child records.
        //    An import from a file that lists the parent's link fields (command.CreateReportLink / CreateAddRecordLink) creates only
        //    those, on the file's own label and number.
        var appPublicId = await _appRepo.GetPublicIdByIdAsync(parent.AppId, ct);
        if (command.CreateReportLink)
        {
            var reportLinkLabel = string.IsNullOrWhiteSpace(command.ReportLinkLabel) ? $"{child.Name} records" : command.ReportLinkLabel.Trim();
            var reportLink = await _fieldFactory.CreateAsync(parent, FieldTypeCodeNames.ReportLink, reportLinkLabel, false,
                new ReportLinkSettings
                {
                    RelationshipId = relId,
                    TargetAppPublicId = appPublicId.ToString(),
                    TargetTablePublicId = child.PublicId.ToString(),
                    TargetFid = refField.Fid!.Value,
                    SourceFid = null, // null = use Record ID# (Fid 3)
                    LinkText = string.IsNullOrWhiteSpace(command.ReportLinkText) ? $"See related {child.Name}" : command.ReportLinkText.Trim(),
                    OpenInNewWindow = false,
                }, ct, explicitFid: command.ReportLinkFid);
            undo.Created(parent, reportLink);
            createdFields.Add(new(reportLink.PublicId, reportLink.Fid!.Value, reportLink.Label ?? reportLink.Name, "reportlink", reportLink.TypeCode));
        }
        // No longer appended to forms automatically: the "{child} details" section (added by the wizard via
        // AddRelationshipFormSectionCommandHandler) shows the child records, so the link field itself stays off the form.
        // parentAddFids.Add(reportLink.Fid!.Value);

        // 6. Auto-create a Formula URL on the parent: "Add {child.Name}" — opens a new child record with the
        //    reference pre-filled to this parent (Quickbase's "Add Child" URL formula). Not appended to forms:
        //    the embedded child records there already have their own Add button.
        if (command.CreateAddRecordLink)
        {
            var addRecordLabel = $"Add {child.Name}";
            var addRecordLink = await _fieldFactory.CreateAsync(parent, FieldTypeCodeNames.FormulaUrl, addRecordLabel, false,
                new FormulaUrlSettings
                {
                    RelationshipId = relId,
                    Template = AddRecordUrlTemplate(child, refField.Fid!.Value, parentFields),
                    LinkText = addRecordLabel,
                    DisplayAsButton = true,
                    OpenTarget = UrlOpenTargets.SamePage,
                }, ct);
            undo.Created(parent, addRecordLink);
            createdFields.Add(new(addRecordLink.PublicId, addRecordLink.Fid!.Value, addRecordLink.Label ?? addRecordLink.Name, "addrecord", addRecordLink.TypeCode));
        }

        // 7. Auto-append new fields to forms that opt in.
        await _fieldFactory.AppendToAutoAddFormsAsync(child.PublicId, childAddFids, ct);
        await _fieldFactory.AppendToAutoAddFormsAsync(parent.PublicId, parentAddFids, ct);

        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, relId.ToString(),
            $"Relationship created: {child.Name} → {parent.Name}", appId: child.AppId, ct: ct, tableId: child.Id);

        return new RelationshipDto
        {
            PublicId = relPublicId,
            ParentTablePublicId = parent.PublicId,
            ParentTableName = parent.Name,
            ChildTablePublicId = child.PublicId,
            ChildTableName = child.Name,
            ParentSingularLabel = string.IsNullOrWhiteSpace(parent.SingularLabel) ? parent.Name : parent.SingularLabel,
            ChildSingularLabel = string.IsNullOrWhiteSpace(child.SingularLabel) ? child.Name : child.SingularLabel,
            ReferenceFid = refField.Fid!.Value,
            ReferenceFieldName = sourceLookup is null ? refField.Name : sourceLookup.Label ?? sourceLookup.Name,
            SourceLookupFid = sourceLookup?.Fid,
            ProxyFid = firstLookup?.Fid,
            DisplayKeyFid = displayKeyFid,
            Fields = createdFields,
            Warnings = new[] { conversionWarning, calculatedProblem, originalsWarning }.Where(w => w is not null).Select(w => w!).ToList(),
        };
    }

    /// <summary>
    /// Turns an existing child field that holds the parent's human key (a name, code, date…) into a column of
    /// parent Record IDs. Stored fields are read decrypted; a Formula field is evaluated per row (it has no
    /// column, so one is created). Every row's value is matched to a parent record through the key column;
    /// a value with no match gets a NULL reference and is kept in a hidden "(original)" text field. Returns a
    /// warning describing that (null when every value matched) plus the Fid of that original field (null if none).
    /// </summary>
    private async Task<(string? Warning, int? OriginalFid)> ConvertExistingFieldValuesAsync(
        AppTable child, IReadOnlyList<AppField> childFields, AppField existing,
        AppTable parent, AppField? keyField, FieldType refType, CreateUndo undo, CancellationToken ct)
    {
        var isFormula = PhysicalNaming.IsComputedTypeCode(existing.TypeCode);
        var rows = await _recordRepo.ListAllRowsDecryptedAsync(child, childFields, ct);

        IReadOnlyList<IReadOnlyDictionary<long, object?>>? computed = null;
        if (isFormula)
        {
            var relational = await _relationalProjector.ProjectAsync(child, childFields, rows, ct);
            computed = _formulaProjector.Project(childFields, rows, relational, child);
        }

        var column = isFormula ? null : PhysicalNaming.GetPhysicalColumnName(existing);
        var rowTexts = new Dictionary<long, string>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (!rows[i].TryGetValue("Id", out var idVal) || idVal is null) continue;
            var value = isFormula ? computed![i].GetValueOrDefault(existing.Fid!.Value) : rows[i].GetValueOrDefault(column!);
            var text = KeyText(value, existing.TypeCode);
            if (!string.IsNullOrEmpty(text)) rowTexts[Convert.ToInt64(idVal)] = text;
        }

        var distinct = rowTexts.Values.Distinct(StringComparer.Ordinal).ToList();
        var typed = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var text in distinct)
            if (KeyFieldResolver.ConvertToColumnType(keyField, text) is { } v) typed[text] = v;

        var found = typed.Count == 0
            ? new Dictionary<object, long>()
            : (await _recordRepo.GetIdsByColumnValuesAsync(
                parent, KeyFieldResolver.ColumnName(keyField), typed.Values.ToList(), ct))
                .ToDictionary(p => p.Key, p => p.Value);

        var parentIdByText = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (text, value) in typed)
        {
            var hit = found.FirstOrDefault(p =>
                Equals(p.Key, value)
                || string.Equals(p.Key.ToString()?.Trim(), text, StringComparison.OrdinalIgnoreCase));
            if (hit.Key is not null) parentIdByText[text] = hit.Value;
        }

        // Rows whose value has no parent record don't block the conversion: their reference becomes NULL and the
        // text they held is kept in a hidden "<label> (original)" field, so nothing the user typed is lost.
        var parentIdByRow = rowTexts.Where(p => parentIdByText.ContainsKey(p.Value))
            .ToDictionary(p => p.Key, p => parentIdByText[p.Value]);
        var unmatchedRows = rowTexts.Where(p => !parentIdByText.ContainsKey(p.Value)).ToList();

        AppField? originalField = null;
        PreservedOriginal? preserve = null;
        string? warning = null;
        if (unmatchedRows.Count > 0)
        {
            var sample = string.Join(", ", unmatchedRows.Select(p => $"\"{p.Value}\"").Distinct().Take(5));
            warning = $"{unmatchedRows.Count} row(s) had no matching record in {parent.Name} ({sample}); their reference was cleared. ";
            var appEncrypted = (await _appRepo.GetByIdAsync(child.AppId, ct))?.IsEncrypted == true;

            // A Formula has no stored value to copy, so its evaluated text is written as plain text — which an
            // encrypted app must not store; there the originals can't be kept (the formula's own value is derived).
            if (isFormula && (appEncrypted || existing.IsEncrypted))
            {
                warning += "The original values could not be kept because the app is encrypted.";
            }
            else
            {
                var label = $"{existing.Label ?? existing.Name} (original)";
                originalField = await _fieldFactory.CreateAsync(child, nameof(Domain.Enums.FieldTypeCode.Text), label, false,
                    new Dictionary<string, bool>(), ct, isEncrypted: !isFormula && existing.IsEncrypted, hidden: true);
                preserve = new PreservedOriginal(originalField,
                    isFormula ? unmatchedRows.ToDictionary(p => p.Key, p => p.Value) : null);
                warning += $"The original values are kept in the hidden field \"{label}\".";
            }
        }

        // The column the values land in. A Formula has none, so create it as a Reference (BIGINT) column.
        var target = existing;
        if (isFormula)
        {
            var physical = PhysicalNaming.ColumnName(existing.Fid!.Value);
            target = new AppField
            {
                Id = existing.Id, Fid = existing.Fid, AppTableId = existing.AppTableId, Name = existing.Name,
                FieldTypeId = refType.Id, TypeCode = refType.Code, PhysicalColumnName = physical,
            };
        }
        try
        {
            if (isFormula)
            {
                await _fieldRepo.UpdatePhysicalColumnNameAsync(existing.Id, target.PhysicalColumnName!, ct);
                existing.PhysicalColumnName = target.PhysicalColumnName;
                await _schemaEngine.AddColumnAsync(child, target, ct);
            }
            await _schemaEngine.ConvertColumnToReferenceAsync(child, target, parentIdByRow, ct, preserve);
        }
        catch
        {
            // The conversion is one transaction, so the data is untouched — just don't leave the empty hidden field behind.
            if (originalField is not null) await _fieldRepo.DeleteAsync(originalField.PublicId, child.Id, CancellationToken.None);
            // A Formula was given a column just above; take it back so the field is the Formula it was, with no stray column.
            if (isFormula)
            {
                try
                {
                    await _schemaEngine.DropColumnIfExistsAsync(child, target, CancellationToken.None);
                    await _fieldRepo.UpdatePhysicalColumnNameAsync(existing.Id, null!, CancellationToken.None);
                    existing.PhysicalColumnName = null;
                }
                catch (Exception) { /* the original failure is the one to report */ }
            }
            throw;
        }

        if (originalField is not null) undo.Created(child, originalField);
        return (warning, originalField?.Fid);
    }

    /// <summary>
    /// Takes back what a failed create had already written, newest first, then records the failure in the audit log (a failed
    /// create used to leave no trace there). Each step runs on its own: one that fails is noted and the rest still run.
    /// </summary>
    private async Task RollbackAsync(CreateUndo undo, Exception error)
    {
        if (!undo.HasChanges || undo.Child is null || undo.Parent is null) return;
        var ct = CancellationToken.None;   // the request may have been cancelled; the clean-up must still happen
        var child = undo.Child;
        var parent = undo.Parent;
        var problems = new List<string>();
        async Task Step(string what, Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { problems.Add($"{what}: {ex.Message}"); }
        }

        // A stored field whose values were rewritten as parent Record IDs: once the relationship row exists, the delete-relationship
        // restore rebuilds its text from the parent's key (and deletes the relationship's lookups, summaries and links with it).
        var restoredByDelete = false;
        if (undo.ExistingDataConverted && undo.RelationshipPublicId is Guid convertedRel)
        {
            await Step("restore the converted field", async () =>
            {
                await new DeleteRelationship.DeleteRelationshipCommandHandler(
                        _tableRepo, _fieldRepo, _relRepo, _recordRepo, _auditRepo,
                        refIndexer: _refIndexer, fieldTypeRepo: _fieldTypeRepo, schemaEngine: _schemaEngine)
                    .HandleAsync(new DeleteRelationship.DeleteRelationshipCommand(convertedRel, Force: true, DeleteRelationship.OriginalFieldRestore.BestEffort), ct);
                restoredByDelete = true;
            });
        }

        // Every field this request created (deleting one already gone is a no-op).
        for (var i = undo.CreatedFields.Count - 1; i >= 0; i--)
        {
            var (field, tableId) = undo.CreatedFields[i];
            await Step($"delete field '{field.Label ?? field.Name}'", () => _fieldRepo.DeleteAsync(field.PublicId, tableId, ct));
        }

        if (undo.UsedLookup is { } usedLookup)
            await Step("unmark the lookup", () => LookupAsReference.SetUsedAsReferenceAsync(_fieldRepo, usedLookup, null, ct));

        if (undo.Existing is { } existing && !restoredByDelete)
        {
            if (undo.ExistingDataConverted)
            {
                // No relationship row yet, so nothing knows which parent key the Record IDs stand for: the field is left as it is.
                problems.Add($"'{existing.Label ?? existing.Name}' was converted to a Reference and could not be put back");
            }
            else
            {
                if (undo.ExistingTypeChanged)
                    await Step($"restore field '{existing.Label ?? existing.Name}'", () => _fieldRepo.UpdateFieldTypeAsync(
                        existing.Id, undo.ExistingFieldTypeId, undo.ExistingSettings, undo.ExistingRequired, ct));
                if (undo.ExistingFormulaColumn is { Length: > 0 } column)
                    await Step($"remove the column added to '{existing.Label ?? existing.Name}'", async () =>
                    {
                        await _schemaEngine.DropColumnIfExistsAsync(child, new AppField
                        {
                            Id = existing.Id, Fid = existing.Fid, AppTableId = existing.AppTableId, Name = existing.Name,
                            TypeCode = FieldTypeCodeNames.Reference, PhysicalColumnName = column,
                        }, ct);
                        await _fieldRepo.UpdatePhysicalColumnNameAsync(existing.Id, null!, ct);
                    });
            }
        }

        if (undo.RelationshipPublicId is Guid relPublicId && !restoredByDelete)
        {
            await Step("delete the relationship", () => _relRepo.SoftDeleteAsync(relPublicId, ct));
            await Step("clear the relationship's usage", () => _refIndexer.RemoveSourceAsync(FieldReferenceSourceTypes.Relationship, relPublicId, ct));
        }

        var description = $"Relationship create failed and was undone: {child.Name} → {parent.Name}. Error: {error.Message}";
        if (problems.Count > 0) description += " Not undone: " + string.Join("; ", problems);
        if (description.Length > 1000) description = description[..1000];
        await Step("audit", () => _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, (undo.RelationshipId ?? child.Id).ToString(),
            description, appId: child.AppId, ct: ct, tableId: child.Id));
    }

    /// <summary>What a create has written so far, so a failure can take it back (see <see cref="RollbackAsync"/>).</summary>
    private sealed class CreateUndo
    {
        public AppTable? Child { get; set; }
        public AppTable? Parent { get; set; }
        public List<(AppField Field, long TableId)> CreatedFields { get; } = [];
        public long? RelationshipId { get; set; }
        public Guid? RelationshipPublicId { get; set; }
        public AppField? UsedLookup { get; set; }

        /// <summary>The existing child field turned into the Reference, as it was before.</summary>
        public AppField? Existing { get; private set; }
        public long ExistingFieldTypeId { get; private set; }
        public string? ExistingSettings { get; private set; }
        public bool ExistingRequired { get; private set; }
        public bool ExistingTypeChanged { get; set; }
        public bool ExistingDataConverted { get; set; }
        public string? ExistingFormulaColumn { get; set; }

        public bool HasChanges => CreatedFields.Count > 0 || RelationshipId is not null || UsedLookup is not null
            || ExistingTypeChanged || ExistingDataConverted || ExistingFormulaColumn is not null;

        public void Created(AppTable table, AppField field) => CreatedFields.Add((field, table.Id));

        public void RememberExisting(AppField field)
        {
            Existing = field;
            ExistingFieldTypeId = field.FieldTypeId;
            ExistingSettings = field.Settings;
            ExistingRequired = field.IsRequired;
        }
    }

    /// <summary>A stored/computed value as the culture-independent text used to look up the parent key. A
    /// Text - Multiple Choice holding a single choice (a JSON array of one) is unwrapped to that choice.</summary>
    /// <summary>The type a Reference target is summarized as: its key's, or Number (the Record ID# it holds) for Sum / Min / Max.</summary>
    private static string? TargetKeyType(AppField target, IReadOnlyDictionary<long, AppField>? referenceKeys, IReadOnlyDictionary<long, AppField>? lookupSources, string function) =>
        ReferenceKeys.ReadsRecordId(target, lookupSources, function) ? "Number" : ReferenceKeys.KeyTypeCode(target, referenceKeys, function);

    private static string? KeyText(object? value, string typeCode)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var text = (value switch
        {
            null => null,
            JsonElement je => je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText(),
            DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", inv) : d.ToString("yyyy-MM-ddTHH:mm:ss", inv),
            DateOnly d => d.ToString("yyyy-MM-dd", inv),
            IFormattable f => f.ToString(null, inv),
            _ => value.ToString(),
        })?.Trim();

        if (typeCode == nameof(Domain.Enums.FieldTypeCode.MultiSelect) && text is { Length: > 0 } && text[0] == '[')
        {
            try
            {
                var items = JsonSerializer.Deserialize<string[]>(text);
                return items is { Length: 1 } ? items[0]?.Trim() : text;   // several choices stay as-is → no match → clear error
            }
            catch (JsonException) { }
        }
        return text;
    }

    /// <summary>A sub-field only makes sense against a composite Address field, and only for one
    /// of its real JSON keys — reject anything else eagerly with a clear message rather than
    /// silently creating a Lookup/Summary that will always resolve to null.</summary>
    private static void ValidateSubField(string? subField, string? fieldTypeCode, string paramName)
    {
        if (subField is null)
            return;

        if (fieldTypeCode != nameof(Domain.Enums.FieldTypeCode.Address))
            throw new ValidationException(new Dictionary<string, string[]>
            {
                [paramName] = ["A sub-field can only target a composite Address field."],
            });

        if (!AddressSubFields.All.Contains(subField))
            throw new ValidationException(new Dictionary<string, string[]>
            {
                [paramName] = [$"Must be one of: {string.Join(", ", AddressSubFields.All)}."],
            });
    }

    /// <summary>
    /// The "Add {child}" link's formula: the child's new-record page with the reference pre-filled
    /// (<c>?prefill_{refFid}=</c>) to the current parent's Record ID#. Blank on an unsaved parent, which
    /// has no Record ID# to link back to. The child table is written as its PublicId (not a
    /// <c>[_DBID_*]</c> alias, which the record-read projector doesn't resolve), so a rename never breaks it;
    /// Record ID# is stored by Fid like any formula reference (see <see cref="Formulas.FormulaCanonicalizer"/>).
    /// </summary>
    private static string AddRecordUrlTemplate(AppTable child, int referenceFid, IReadOnlyList<AppField> parentFields)
    {
        var recordIdField = parentFields.FirstOrDefault(f => f.Fid == 3);
        var recordIdLabel = string.IsNullOrWhiteSpace(recordIdField?.Label) ? recordIdField?.Name ?? "Record ID#" : recordIdField.Label;
        var recordId = $"[{FieldIdReference.Prefix}3{FieldIdReference.SnapshotSeparator}{recordIdLabel}]";
        return $"If(IsNull({recordId}), \"\", URLRoot() & \"app/\" & AppID() & \"/tables/{child.PublicId}/records/new?prefill_{referenceFid}=\" & ToText({recordId}))";
    }

    private static string Serialize(object settings) => JsonSerializer.Serialize(settings, JsonOpts);

    // Compile-time guard that the field-type code strings match the enum.
    private static class FieldTypeCodeNames
    {
        public const string Reference = nameof(Domain.Enums.FieldTypeCode.Reference);
        public const string Lookup = nameof(Domain.Enums.FieldTypeCode.Lookup);
        public const string Summary = nameof(Domain.Enums.FieldTypeCode.Summary);
        public const string ReportLink = nameof(Domain.Enums.FieldTypeCode.ReportLink);
        public const string FormulaUrl = RelationshipFieldFactory.FormulaUrlTypeCode;
    }
}
