using System.Globalization;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Formulas;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Relationships.Commands.DeleteRelationship;

public class DeleteRelationshipCommandHandler
{
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRelationshipRepository _relRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IAuditRepository _auditRepo;
    private readonly IReportRepository? _reportRepo;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly IFieldTypeRepository? _fieldTypeRepo;
    private readonly ISchemaEngineService? _schemaEngine;
    private readonly IFormRepository? _formRepo;
    private readonly IPipelineRepository? _pipelineRepo;

    // Stored types a converted field is put back to as itself, filled from the parent's key text. A Formula is put back
    // as the formula (it recomputes). Any other original type comes back as a Text field holding that text.
    private static readonly HashSet<string> RestorableTypeCodes = new(StringComparer.OrdinalIgnoreCase)
        { "Text", "MultiSelect", "Number", "Currency", "Date", "DateTime" };

    // Parent key types a reference created with the relationship is rebuilt as, filled with the key's values. Any other
    // key comes back as a Text field holding the key text.
    private static readonly HashSet<string> KeyRestorableTypeCodes = new(StringComparer.OrdinalIgnoreCase)
        { "Text", "TextMultiLine", "SingleSelect", "Email", "Phone", "Url", "Number", "Currency", "Percent", "Rating", "Date", "DateTime" };

    private const int RecordIdFid = 3;

    private enum RestoreOutcome { Restored, RevertToNumber, Failed }

    public DeleteRelationshipCommandHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRelationshipRepository relRepo,
        IRecordRepository recordRepo,
        IAuditRepository auditRepo,
        IReportRepository? reportRepo = null,
        IFieldReferenceIndexer? refIndexer = null,
        IFieldTypeRepository? fieldTypeRepo = null,
        ISchemaEngineService? schemaEngine = null,
        IFormRepository? formRepo = null,
        IPipelineRepository? pipelineRepo = null)
    {
        _pipelineRepo = pipelineRepo;
        _formRepo = formRepo;
        _fieldTypeRepo = fieldTypeRepo;
        _schemaEngine = schemaEngine;
        _reportRepo = reportRepo;
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _relRepo = relRepo;
        _recordRepo = recordRepo;
        _auditRepo = auditRepo;
    }

    public async Task HandleAsync(DeleteRelationshipCommand command, CancellationToken ct = default)
    {
        var rel = await _relRepo.GetByPublicIdAsync(command.RelationshipPublicId, ct)
            ?? throw new NotFoundException("Relationship", command.RelationshipPublicId);

        var child = await _tableRepo.GetByIdAsync(rel.ChildTableId, ct);
        var parent = await _tableRepo.GetByIdAsync(rel.ParentTableId, ct);
        var childFields = await _fieldRepo.ListByTableAsync(child.Id, ct);
        var parentFields = await _fieldRepo.ListByTableAsync(parent.Id, ct);

        var refField = childFields.FirstOrDefault(f => f.Id == rel.ReferenceFieldId);
        // An unlinked relationship (its reference field was turned into Text, Number, ...): the field is the user's plain data now, so it is
        // kept exactly as it is — not read as links, restored or reverted — and only the relationship's own lookups and summaries go.
        var referenceIsLinked = ReferenceLinkState.IsLinked(refField);

        await EnsurePipelinesDoNotUseAsync(rel, null, ct);

        // A lookup of this relationship that is the reference field of another relationship would be deleted with it, leaving that
        // relationship nothing to decide its parent from: that relationship has to be deleted first.
        if (childFields.FirstOrDefault(f => f.TypeCode == "Lookup" && !f.IsDeleted
                && FormulaTypeMap.ParseLookupSettings(f.Settings) is { } ls && ls.RelationshipId == rel.Id && ls.UsedAsReferenceFid is not null)
            is { } usedLookup)
            throw new ConflictException(
                $"The lookup field '{usedLookup.Label ?? usedLookup.Name}' is the reference field of another relationship. Delete that relationship first.");

        // Restrict: deleting the reference field would orphan child links.
        if (!command.Force && refField is not null && referenceIsLinked && await _recordRepo.HasAnyDataAsync(child, refField, ct))
            throw new ConflictException(
                $"This relationship is in use — some {child.Name} records reference a {parent.Name}. " +
                "Clear those references first, or force-delete the relationship.");

        // The kept field's reserved `unlinkedReference` settings point at this relationship's ids: stale once it is gone, so they go
        // (everything else in its settings stays).
        if (refField is { IsDeleted: false } && !referenceIsLinked && UnlinkedReferenceSettings.RawOf(refField.Settings) is not null)
            await _fieldRepo.UpdateSettingsAsync(refField.Id, UnlinkedReferenceSettings.Strip(refField.Settings), ct);

        // Soft-delete the participating fields.
        if (refField is not null && referenceIsLinked)
        {
            if (FormulaTypeMap.ParseReferenceSettings(refField.Settings)?.SourceLookupFid is int sourceLookupFid)
            {
                // Made from a Lookup: the hidden Reference (and its "(original)" field) only ever held what the Lookup decided, so both
                // go; the Lookup stays as it was, no longer marked as a reference.
                await _fieldRepo.DeleteAsync(refField.PublicId, child.Id, ct);
                if (OriginalFieldOf(refField, childFields) is { IsDeleted: false } lookupOriginal)
                    await _fieldRepo.DeleteAsync(lookupOriginal.PublicId, child.Id, ct);
                if (childFields.FirstOrDefault(f => f.Fid == sourceLookupFid && f.TypeCode == "Lookup") is { } sourceLookup)
                    await LookupAsReference.SetUsedAsReferenceAsync(_fieldRepo, sourceLookup, null, ct);
            }
            else if (rel.ReferenceFieldIsExisting)
            {
                // The reference field existed before this relationship was created. Turn it back into a real field
                // holding what the user sees now (the parent's key text), so deleting the relationship loses nothing.
                var (outcome, why) = command.Restore == OriginalFieldRestore.None
                    ? (RestoreOutcome.RevertToNumber, (string?)null)
                    : await TryRestoreOriginalFieldAsync(rel, child, parent, childFields, parentFields, refField, ct);
                if (outcome == RestoreOutcome.Failed)
                {
                    // Nothing was changed. Strict refuses (the text would be lost); best effort reverts to Number as before.
                    if (command.Restore == OriginalFieldRestore.Strict)
                        throw new ConflictException(
                            $"Can't delete this relationship without losing the data in '{refField.Label ?? refField.Name}': {why}");
                    Console.WriteLine($"[DeleteRelationship] '{refField.Name}' (fid {refField.Fid}) reverted to Number, not restored: {why}");
                }
                if (outcome != RestoreOutcome.Restored)
                {
                    await _fieldRepo.RevertToNumberFieldAsync(refField.Id, ct);
                    await DeleteCalculatedOriginalAsync(refField, childFields, child, ct);
                }
            }
            else if (command.Restore != OriginalFieldRestore.None)
            {
                // The reference field was auto-created for this relationship. It's kept as a real field of the parent key's
                // type (a Date key gives a Date field), each row holding the key value it showed, so deleting the
                // relationship loses nothing. When that can't be done it is still kept, as a plain Number holding the Record IDs.
                var (outcome, why) = await TryRestoreOriginalFieldAsync(rel, child, parent, childFields, parentFields, refField, ct);
                if (outcome == RestoreOutcome.Failed)
                    Console.WriteLine($"[DeleteRelationship] '{refField.Name}' (fid {refField.Fid}) reverted to Number, not restored: {why}");
                if (outcome != RestoreOutcome.Restored)
                {
                    await _fieldRepo.RevertToNumberFieldAsync(refField.Id, ct);
                    await DeleteCalculatedOriginalAsync(refField, childFields, child, ct);
                }
            }
            else
            {
                // Auto-created, and its table is being deleted anyway — delete it, with the hidden "(original)" field an
                // import may have added beside it.
                await _fieldRepo.DeleteAsync(refField.PublicId, child.Id, ct);
                if (OriginalFieldOf(refField, childFields) is { } originalField)
                    await _fieldRepo.DeleteAsync(originalField.PublicId, child.Id, ct);
            }
        }

        foreach (var f in childFields.Where(f => f.TypeCode == "Lookup"
            && FormulaTypeMap.ParseLookupSettings(f.Settings)?.RelationshipId == rel.Id))
            await _fieldRepo.DeleteAsync(f.PublicId, child.Id, ct);

        foreach (var f in parentFields.Where(f => f.TypeCode == "Summary"
            && FormulaTypeMap.ParseSummarySettings(f.Settings)?.RelationshipId == rel.Id))
            await _fieldRepo.DeleteAsync(f.PublicId, parent.Id, ct);

        foreach (var f in parentFields.Where(f => f.TypeCode == "ReportLink"
            && FormulaTypeMap.ParseReportLinkSettings(f.Settings)?.RelationshipId == rel.Id))
            await _fieldRepo.DeleteAsync(f.PublicId, parent.Id, ct);

        foreach (var f in parentFields.Where(f => f.TypeCode == RelationshipFieldFactory.FormulaUrlTypeCode
            && FormulaTypeMap.ParseFormulaUrlSettings(f.Settings)?.RelationshipId == rel.Id))
            await _fieldRepo.DeleteAsync(f.PublicId, parent.Id, ct);

        // The hidden "Embedded for {Parent}" report(s) the wizard created for this relationship go with it.
        if (_reportRepo is not null)
        {
            foreach (var reportId in await _reportRepo.ListPublicIdsByRelationshipAsync(rel.PublicId, ct))
            {
                // The "{Child} details" Report element on the parent's forms points at this report - remove it too.
                if (_formRepo is not null) await _formRepo.DeleteReportElementsAsync(reportId, ct);
                await _reportRepo.DeleteAsync(reportId, ct);
                await _refIndexer.RemoveSourceAsync(FieldReferenceSourceTypes.Report, reportId, ct);
            }
        }

        await _relRepo.SoftDeleteAsync(rel.PublicId, ct);
        await _refIndexer.RemoveSourceAsync(FieldReferenceSourceTypes.Relationship, rel.PublicId, ct);

        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, rel.Id.ToString(),
            $"Relationship deleted: {child.Name} → {parent.Name}", appId: rel.AppId, ct: ct, tableId: child.Id);
    }

    /// <summary>
    /// Deleting a relationship removes the fields it created (its Lookup, Summary, Report Link and Formula-URL fields; the
    /// reference field is kept as a real field). Blocks the delete when a PowerFlow uses any of them.
    /// <paramref name="ignoreTableId"/> is a table that is itself being deleted — its own fields are covered by the table check.
    /// </summary>
    public async Task EnsurePipelinesDoNotUseAsync(Relationship rel, long? ignoreTableId, CancellationToken ct)
    {
        if (_pipelineRepo is null) return;

        var child = await _tableRepo.GetByIdAsync(rel.ChildTableId, ct);
        var parent = await _tableRepo.GetByIdAsync(rel.ParentTableId, ct);
        var childFields = await _fieldRepo.ListByTableAsync(child.Id, ct);
        var parentFields = await _fieldRepo.ListByTableAsync(parent.Id, ct);

        var removedFromChild = childFields.Where(f => f.TypeCode == "Lookup"
            && FormulaTypeMap.ParseLookupSettings(f.Settings)?.RelationshipId == rel.Id).ToList();

        var removedFromParent = parentFields.Where(f =>
            (f.TypeCode == "Summary" && FormulaTypeMap.ParseSummarySettings(f.Settings)?.RelationshipId == rel.Id) ||
            (f.TypeCode == "ReportLink" && FormulaTypeMap.ParseReportLinkSettings(f.Settings)?.RelationshipId == rel.Id) ||
            (f.TypeCode == RelationshipFieldFactory.FormulaUrlTypeCode && FormulaTypeMap.ParseFormulaUrlSettings(f.Settings)?.RelationshipId == rel.Id)).ToList();

        if (child.Id != ignoreTableId)
            await PipelineDependencyGuard.EnsureFieldsNotUsedAsync(_pipelineRepo, child, removedFromChild, ct);
        if (parent.Id != ignoreTableId)
            await PipelineDependencyGuard.EnsureFieldsNotUsedAsync(_pipelineRepo, parent, removedFromParent, ct);
    }

    /// <summary>
    /// Turns a Reference that was converted from an existing field (or created with the relationship and holding data) back
    /// into a real field, so deleting the relationship loses nothing:
    ///   • it was a stored type we can rebuild (Text, Number, Date…) → that type again, each row holding the parent's key
    ///     text (a row whose reference was NULL gets the value kept in the hidden "(original)" field);
    ///   • it was a Formula → the formula again (it recomputes; its physical column is dropped);
    ///   • any other type, or one recorded before this was tracked with a non-numeric key → a Text field with that text;
    ///   • created with the relationship → the parent key's type (a Date key gives a Date field, with the key's display
    ///     settings), each row holding the key value; Text when the key is of a type we don't rebuild, or when text kept in
    ///     the "(original)" field isn't a value of that type; RevertToNumber when the key is Record ID# and no
    ///     "(original)" text was kept;
    ///   • it was an already-numeric field holding Record IDs (metadata-only conversion) → RevertToNumber, which is exact.
    /// Failed (with the reason) means the schema engine couldn't do it (e.g. SQL-enclave encryption, a blocking index);
    /// nothing has been changed in that case.
    /// </summary>
    private async Task<(RestoreOutcome Outcome, string? Why)> TryRestoreOriginalFieldAsync(
        Relationship rel, AppTable child, AppTable parent,
        IReadOnlyList<AppField> childFields, IReadOnlyList<AppField> parentFields, AppField refField, CancellationToken ct)
    {
        if (_fieldTypeRepo is null || _schemaEngine is null) return (RestoreOutcome.RevertToNumber, null);   // legacy construction

        var settings = FormulaTypeMap.ParseReferenceSettings(refField.Settings);
        var displayKey = KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields);
        var originalField = OriginalFieldOf(refField, childFields);
        var originalTypeCode = settings?.OriginalTypeCode;
        string? keyTypeCode = null;   // set when the field comes back as the parent key's type
        if (originalTypeCode is null && !rel.ReferenceFieldIsExisting)
        {
            // Created with the relationship, so there's no earlier type: it comes back as the parent key's type. Record ID#
            // keys are already the stored values (Number is exact); a key of a type we don't rebuild comes back as Text.
            if (displayKey is null && originalField is null) return (RestoreOutcome.RevertToNumber, null);
            var keyCode = displayKey is null || displayKey.Fid == RecordIdFid
                ? nameof(Domain.Enums.FieldTypeCode.Number)
                : displayKey.TypeCode;
            keyTypeCode = KeyRestorableTypeCodes.Contains(keyCode) ? keyCode : null;
            originalTypeCode = keyTypeCode ?? nameof(Domain.Enums.FieldTypeCode.Text);
        }
        else if (originalTypeCode is null)
        {
            // Not recorded: a numeric key means the field was already numeric (Record IDs) — Number is exactly right.
            // Otherwise it held the parent's key text (an older relationship), so give that back as Text.
            if (displayKey is null || displayKey.TypeCode == nameof(Domain.Enums.FieldTypeCode.Number))
                return (RestoreOutcome.RevertToNumber, null);
            originalTypeCode = nameof(Domain.Enums.FieldTypeCode.Text);
        }

        if (originalTypeCode.StartsWith("Formula", StringComparison.OrdinalIgnoreCase))
        {
            var formulaType = await _fieldTypeRepo.GetByCodeAsync(originalTypeCode, ct);
            if (formulaType is null) return (RestoreOutcome.Failed, $"field type '{originalTypeCode}' not found");
            // A Formula has no stored values: the formula itself is the data, so putting it back loses nothing.
            // The type goes back FIRST and the column is dropped after: a Formula never reads a column, so a failure at any point
            // leaves at worst a spare column. Dropping first left a Reference field without its column when the type update then
            // failed or the request was cancelled — a ghost field that breaks every read of the table (UAT, 10 Dec 2026).
            await _fieldRepo.UpdateFieldTypeAsync(refField.Id, formulaType.Id, settings?.OriginalSettings, refField.IsRequired, ct);
            try
            {
                await _fieldRepo.UpdatePhysicalColumnNameAsync(refField.Id, null!, CancellationToken.None);
                await _schemaEngine.DropColumnIfExistsAsync(child, refField, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The field is the Formula it was; the leftover column is unused (a later Formula → Reference reuses it).
                Console.WriteLine($"[DeleteRelationship] '{refField.Name}' (fid {refField.Fid}) is a Formula again, but its old column was not dropped: {ex.Message}");
            }
            if (originalField is not null) await _fieldRepo.DeleteAsync(originalField.PublicId, child.Id, ct);
            return (RestoreOutcome.Restored, null);
        }

        // Anything that isn't a stored type we can rebuild comes back as Text (its settings no longer apply). One rebuilt
        // as the key's type takes the key's display settings (decimals, currency symbol, date format…).
        var rebuildAsItself = keyTypeCode is null && RestorableTypeCodes.Contains(originalTypeCode);
        var restoredTypeCode = keyTypeCode ?? (rebuildAsItself ? originalTypeCode : nameof(Domain.Enums.FieldTypeCode.Text));
        var restoredSettings = keyTypeCode is not null ? displayKey?.Settings : rebuildAsItself ? settings?.OriginalSettings : null;

        var originalCol = originalField is null ? null : PhysicalNaming.ColumnName(originalField.Fid!.Value);
        var refCol = PhysicalNaming.ColumnName(refField.Fid!.Value);

        var rows = await _recordRepo.ListAllRowsDecryptedAsync(child, childFields, ct);
        var parentIds = new HashSet<long>();
        foreach (var row in rows)
            if (row.TryGetValue(refCol, out var v) && v is not null && long.TryParse(v.ToString(), out var pid)) parentIds.Add(pid);
        var parentRows = parentIds.Count == 0
            ? new Dictionary<long, IReadOnlyDictionary<string, object?>>()
            : (await _recordRepo.GetRowsByIdsAsync(parent, parentFields, parentIds, ct)).ToDictionary(p => p.Key, p => p.Value);

        // The value the parent's key shows as: Record ID# when the relationship has no other display key.
        var keyCol = KeyFieldResolver.ColumnName(displayKey);
        var keyFidCol = displayKey?.Fid is int kf ? PhysicalNaming.ColumnName(kf) : null;

        var textByRow = new Dictionary<long, string>();
        var originalTextRows = new List<long>();
        foreach (var row in rows)
        {
            if (!row.TryGetValue("Id", out var idVal) || idVal is null) continue;
            var rowId = Convert.ToInt64(idVal);
            string? text = null;
            if (row.TryGetValue(refCol, out var rv) && rv is not null && long.TryParse(rv.ToString(), out var parentId))
            {
                if (displayKey is null) text = parentId.ToString();
                else if (parentRows.TryGetValue(parentId, out var prow))
                {
                    if (!prow.TryGetValue(keyCol, out var keyValue) && keyFidCol is not null) prow.TryGetValue(keyFidCol, out keyValue);
                    if (keyValue is not null) text = KeyValueText(keyValue, keyTypeCode);
                }
            }
            if (string.IsNullOrEmpty(text) && originalCol is not null && row.TryGetValue(originalCol, out var ov))
            {
                text = ov?.ToString();
                if (!string.IsNullOrEmpty(text)) originalTextRows.Add(rowId);
            }
            if (string.IsNullOrEmpty(text)) continue;
            textByRow[rowId] = text;
        }

        // Text an import kept for rows that matched no parent goes into a field of the key's type only when it is a value
        // of that type (e.g. a date for a Date key); when some isn't, the field comes back as Text so nothing is lost.
        if (keyTypeCode is not null && originalTextRows.Count > 0)
        {
            var typedTexts = originalTextRows.ToDictionary(id => id, id => AsKeyTypeText(keyTypeCode, textByRow[id]));
            if (typedTexts.Values.Any(t => t is null))
            {
                restoredTypeCode = nameof(Domain.Enums.FieldTypeCode.Text);
                restoredSettings = null;
            }
            else
                foreach (var (id, typed) in typedTexts) textByRow[id] = typed!;
        }

        var restoredType = await _fieldTypeRepo.GetByCodeAsync(restoredTypeCode, ct);
        if (restoredType is null) return (RestoreOutcome.Failed, $"field type '{restoredTypeCode}' not found");

        // A Text - Multiple Choice column holds a JSON array of the chosen values.
        if (restoredType.Code.Equals("MultiSelect", StringComparison.OrdinalIgnoreCase))
            foreach (var id in textByRow.Keys.ToList())
                textByRow[id] = System.Text.Json.JsonSerializer.Serialize(new[] { textByRow[id] });

        var restoredField = new AppField
        {
            Id = refField.Id, Fid = refField.Fid, AppTableId = refField.AppTableId, Name = refField.Name,
            FieldTypeId = restoredType.Id, TypeCode = restoredType.Code, PhysicalColumnName = refField.PhysicalColumnName,
            IsEncrypted = refField.IsEncrypted,
        };
        // In an encrypted app the restored column holds ciphertext, like every other column of the table.
        var storedByRow = await _recordRepo.EncryptColumnTextsAsync(child, restoredField, textByRow, ct);
        if (!await _schemaEngine.RestoreColumnFromReferenceAsync(child, restoredField, storedByRow, ct))
            return (RestoreOutcome.Failed, "the column couldn't be rebuilt (SQL-enclave encryption, or an index/constraint on it — see the [RestoreColumnFromReference] line in the API log)");

        await _fieldRepo.UpdateFieldTypeAsync(refField.Id, restoredType.Id, restoredSettings, refField.IsRequired, ct);
        // "Must be unique" stays on: its index went with the old column, so build it on the restored one.
        if (refField.IsUnique)
        {
            try { await _schemaEngine.SetUniqueAsync(child, restoredField, true, ct); }
            catch (Exception ex)
            {
                // The field and its values are kept; saving the field again rebuilds the index (UpdateFieldCommandHandler).
                Console.WriteLine($"[DeleteRelationship] '{refField.Name}' (fid {refField.Fid}) restored, but its unique index wasn't rebuilt: {ex.Message}");
            }
        }
        // Its values now live in the restored field, so the hidden helper has nothing left to hold.
        if (originalField is not null) await _fieldRepo.DeleteAsync(originalField.PublicId, child.Id, ct);
        return (RestoreOutcome.Restored, null);
    }

    /// <summary>The hidden "(original)" text field a reference keeps unmatched values in, if it has one.</summary>
    /// <summary>A calculated Reference's "(original)" field only ever held its formula's value (worked out, never typed), so once
    /// the Reference is no longer restored as that formula it has nothing to keep: delete it rather than leave a hidden orphan.
    /// A Reference that is not calculated keeps its "(original)" field — that one can hold text a user typed or imported.</summary>
    private async Task DeleteCalculatedOriginalAsync(AppField refField, IReadOnlyList<AppField> childFields, AppTable child, CancellationToken ct)
    {
        if (!CalculatedReferenceResolver.IsCalculatedField(refField)) return;
        if (OriginalFieldOf(refField, childFields) is { IsDeleted: false } original)
            await _fieldRepo.DeleteAsync(original.PublicId, child.Id, ct);
    }

    private static AppField? OriginalFieldOf(AppField refField, IReadOnlyList<AppField> childFields) =>
        FormulaTypeMap.ParseReferenceSettings(refField.Settings)?.OriginalFid is int ofid
            ? childFields.FirstOrDefault(f => f.Fid == ofid)
            : null;

    /// <summary>The text a parent key value is stored as in the rebuilt field. A Date &amp; Time key keeps its time.</summary>
    private static string KeyValueText(object keyValue, string? keyTypeCode) =>
        keyValue is DateTime dt && keyTypeCode == "DateTime"
            ? dt.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture)
            : KeyFieldResolver.FormatForSubmit(keyValue);

    /// <summary>Text kept in the "(original)" field as a value of the key's type, in the form its column takes; null when
    /// it isn't one.</summary>
    private static string? AsKeyTypeText(string keyTypeCode, string text) => keyTypeCode switch
    {
        "Number" or "Currency" or "Percent" =>
            decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d.ToString(CultureInfo.InvariantCulture) : null,
        "Rating" =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i.ToString(CultureInfo.InvariantCulture) : null,
        "Date" =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
        "DateTime" =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture) : null,
        _ => text,
    };
}
