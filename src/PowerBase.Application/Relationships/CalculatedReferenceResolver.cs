using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;
using PowerBase.Formula.Evaluation;
using PowerBase.Formula.Types;

namespace PowerBase.Application.Relationships;

/// <summary>
/// Works out the parent of a calculated Reference — one whose <see cref="ReferenceSettings.FormulaExpression"/> is set,
/// because it was made from a Formula field. The user does not pick the parent: the formula returns the parent's key
/// value, and the parent record with that key becomes the reference. The stored column is the same parent Record ID a
/// picked Reference holds, so lookups, summaries, joins and filters are unchanged.
/// <para>Called from every record write (create, update) with the values about to be stored. A value submitted for a
/// calculated Reference is ignored (<see cref="WithoutCalculated"/>); the formula result replaces it. A formula that
/// returns nothing, or a key no parent has, leaves the reference blank. When the key matches several parents (a
/// non-unique key) the first is used.</para>
/// </summary>
public static class CalculatedReferenceResolver
{
    /// <summary>The Reference fields of the table that are calculated, with their settings.</summary>
    public static IReadOnlyList<(AppField Field, ReferenceSettings Settings)> CalculatedFields(IReadOnlyList<AppField> fields)
    {
        List<(AppField, ReferenceSettings)>? found = null;
        foreach (var f in fields)
        {
            if (f.TypeCode != "Reference" || !f.Fid.HasValue) continue;
            var s = FormulaTypeMap.ParseReferenceSettings(f.Settings);
            if (!IsCalculated(s) || s!.ParentTableId is null) continue;
            (found ??= []).Add((f, s));
        }
        return found ?? (IReadOnlyList<(AppField, ReferenceSettings)>)[];
    }

    /// <summary>True for a calculated Reference's settings: its parent is worked out from a formula
    /// (<see cref="ReferenceSettings.FormulaExpression"/>) or from a child Lookup's value (<see cref="ReferenceSettings.SourceLookupFid"/>).</summary>
    public static bool IsCalculated(ReferenceSettings? settings) =>
        settings is not null && (!string.IsNullOrWhiteSpace(settings.FormulaExpression) || settings.SourceLookupFid is not null || HasEmptyFormula(settings));

    /// <summary>A formula with an empty box: Change Type to a formula type that fits the key leaves <see cref="ReferenceSettings.FormulaExpression"/>
    /// "" (empty, not null) with its <see cref="ReferenceSettings.FormulaResultType"/> (Quickbase live test 2). It is calculated — no parent can be
    /// picked — and every record's parent is blank until a formula is saved on the field page.</summary>
    public static bool HasEmptyFormula(ReferenceSettings? settings) =>
        settings is { FormulaExpression.Length: 0 } && !string.IsNullOrWhiteSpace(settings.FormulaResultType);

    /// <summary>True when <paramref name="field"/> is a calculated Reference (see <see cref="IsCalculated(ReferenceSettings?)"/>).</summary>
    public static bool IsCalculatedField(AppField? field) =>
        field?.TypeCode == "Reference" && IsCalculated(FormulaTypeMap.ParseReferenceSettings(field.Settings));

    /// <summary>The Lookup a Lookup-made calculated Reference reads, when it still exists and pulls through a stored Reference.</summary>
    private static AppField? SourceLookupOf(ReferenceSettings settings, IReadOnlyList<AppField> fields) =>
        settings.SourceLookupFid is int fid ? fields.FirstOrDefault(f => f.Fid == fid && f.TypeCode == "Lookup" && !f.IsDeleted) : null;

    /// <summary>Whether a write of <paramref name="writtenFids"/> can change the Lookup's value: it sets the Reference the Lookup
    /// pulls through (or the Lookup itself, which a client may send and which is then ignored).</summary>
    private static bool LookupInputWritten(AppField lookup, IReadOnlyCollection<long> writtenFids) =>
        writtenFids.Contains(lookup.Fid!.Value)
        || (FormulaTypeMap.ParseLookupSettings(lookup.Settings)?.ReferenceFid is int refFid && writtenFids.Contains(refFid));

    /// <summary>The submitted values without those for calculated References: a user, form or API call cannot choose the
    /// parent of a calculated Reference, so what they send for it is dropped before the write is checked.</summary>
    public static IReadOnlyDictionary<long, object?> WithoutCalculated(IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, object?> values)
    {
        var calculated = CalculatedFields(fields);
        if (calculated.Count == 0 || values.Count == 0) return values;
        var skip = calculated.Select(c => (long)c.Field.Fid!.Value).ToHashSet();
        if (!values.Keys.Any(skip.Contains)) return values;
        return values.Where(kv => !skip.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>The parent Record ID (or null: no parent) for each calculated Reference that needs working out, by Fid.
    /// <paramref name="values"/> is the record as it will be stored (on an update: the stored values with the written ones on
    /// top). <paramref name="writtenFids"/> is what this write changes; on an update a Reference is only recalculated when
    /// its formula reads one of those fields (or reads a field chosen per record). Null = a new record: all are worked out.
    /// A formula that no longer compiles is left alone — the stored parent stays. A parent the Reference's dropdown filter would
    /// not offer (<see cref="PassesFilterAsync"/>) is not linked: the record gets no parent.</summary>
    public static async Task<Dictionary<long, object?>> ResolveAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, object?> values,
        IReadOnlyCollection<long>? writtenFids,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRelationshipRepository? relRepo,
        FormulaEngine engine,
        CancellationToken ct,
        ReferenceFilterUsers? users = null,
        TimeZoneInfo? timeZone = null,
        string? dateFormat = null)
    {
        var result = new Dictionary<long, object?>();
        var calculated = CalculatedFields(fields);
        if (calculated.Count == 0) return result;

        var schema = new AppFieldSchema(fields);
        var aliasSchema = await AppTableAliasSchema.BuildAsync(tableRepo, table.AppId, ct);
        var crossTable = new CrossTableQueryContext(tableRepo, fieldRepo, recordRepo, table);
        var context = new CrossTableRecordContext(new StructuredValueContext(new ValuesRecordContext(values), fields), crossTable);
        var options = new EvaluationOptions { TableId = table.PublicId.ToString(), UtcNow = DateTime.UtcNow, TimeZone = timeZone ?? TimeZoneInfo.Utc, DateFormat = dateFormat };

        foreach (var (field, settings) in calculated)
        {
            var fid = (long)field.Fid!.Value;
            string? keyText;
            if (settings.SourceLookupFid is not null)
            {
                // Made from a Lookup: the key is the Lookup's value — the source field on the parent its own Reference points at.
                if (SourceLookupOf(settings, fields) is not { } lookup) continue;
                if (writtenFids is not null && !LookupInputWritten(lookup, writtenFids) && !ControllingFieldWritten(settings, fields, writtenFids))
                    continue;
                var lookupValue = await LookupValueAsync(lookup, fields, values, tableRepo, fieldRepo, recordRepo, null, ct);
                if (!lookupValue.Known) continue;
                keyText = KeyText(lookupValue.Value);
            }
            else if (string.IsNullOrWhiteSpace(settings.FormulaExpression))
            {
                // An empty formula (Change Type to a formula type starts one): no parent until a formula is saved on the field page.
                result[fid] = null;
                continue;
            }
            else
            {
                var expected = FormulaTypeMap.ParseExpected(settings.FormulaResultType) ?? FormulaType.Text;
                var compiled = engine.Compile(settings.FormulaExpression!, schema, expected, aliasSchema);
                if (compiled.HasErrors) continue;

                if (writtenFids is not null
                    && !compiled.UsesDynamicFieldReference
                    && !compiled.ReferencedFieldIds.Any(writtenFids.Contains)
                    && !ControllingFieldWritten(settings, fields, writtenFids))
                    continue;

                try { keyText = KeyText(FormulaRawValue.ToRaw(engine.Evaluate(compiled, context, options))); }
                catch (FormulaEvaluationException) { continue; }
            }

            var originalFid = OriginalFieldOf(settings, fields)?.Fid;
            if (string.IsNullOrWhiteSpace(keyText))
            {
                result[fid] = null;
                if (originalFid is int blankOriginal) result[blankOriginal] = null;
                continue;
            }

            var parent = await tableRepo.GetByIdAsync(settings.ParentTableId!.Value, ct);
            var rel = settings.RelationshipId is long relId && relRepo is not null ? await relRepo.GetByIdAsync(relId, ct) : null;
            var parentFields = await fieldRepo.ListByTableAsync(parent.Id, ct);
            var parentId = await FindParentRecordIdAsync(parent, rel, parentFields, keyText, recordRepo, ct);
            if (parentId is long id && ReferenceFilterResolver.HasFilter(settings))
            {
                var formValues = await ControllingValuesAsync(settings, fields, values, tableRepo, fieldRepo, recordRepo, null, ct);
                if (!await PassesFilterAsync(settings, fields, parent, parentFields, id, formValues, tableRepo, fieldRepo, recordRepo, relRepo, users, ct))
                    parentId = null;
            }
            result[fid] = parentId;
            // No parent: the formula's value is kept in the hidden "(original)" field, so the grid shows it (as Quickbase shows the
            // formula's value) and the re-link job can link the record once a parent with that key is added.
            if (originalFid is int o) result[o] = parentId is null ? keyText : null;
        }
        return result;
    }

    /// <summary>Whether the parent a formula found is one the Reference's dropdown would offer for this record — the same
    /// check <see cref="ReferenceWriteValidator"/> makes for a parent picked by hand: literal conditions, conditions on this
    /// record's own fields (<paramref name="formValues"/>, from <see cref="ControllingValuesAsync"/>), and user conditions
    /// (<paramref name="users"/>). True when the Reference has no filter, or no condition applies.</summary>
    private static async Task<bool> PassesFilterAsync(
        ReferenceSettings settings, IReadOnlyList<AppField> fields, AppTable parent, IReadOnlyList<AppField> parentFields,
        long parentRowId, IReadOnlyDictionary<int, string?> formValues,
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IRecordRepository recordRepo, IRelationshipRepository? relRepo,
        ReferenceFilterUsers? users, CancellationToken ct)
    {
        if (!ReferenceFilterResolver.HasFilter(settings)) return true;
        var clauses = await ReferenceFilterResolver.BuildAsync(settings, fields, parentFields, formValues, tableRepo, fieldRepo, ct,
            relRepo: relRepo, recordRepo: recordRepo, users: users);
        return clauses.Count == 0 || await recordRepo.MatchesReferenceFilterAsync(parent, parentRowId, clauses, ct);
    }

    /// <summary>The filter's controlling values for one record (<paramref name="values"/>: Fid → value as it will be stored),
    /// as the invariant text the filter compares. Only values known here are included; a condition whose controlling value
    /// isn't known is left out, as the validator does for a controlling field that isn't part of a write:
    /// <list type="bullet">
    /// <item>a stored field of this table: its value;</item>
    /// <item>a Lookup through a picked Reference: the source value on that parent (as the validator works it out);</item>
    /// <item>a Formula, Summary, Report Link, another calculated Reference, or a Lookup through one: unknown — worked out
    /// after the save.</item>
    /// </list>
    /// <paramref name="lookupCache"/> (bulk) keeps a Lookup's value per parent, so repeated parents are read once.</summary>
    private static async Task<Dictionary<int, string?>> ControllingValuesAsync(
        ReferenceSettings settings, IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, object?> values,
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IRecordRepository recordRepo,
        Dictionary<string, (bool Known, object? Value)>? lookupCache, CancellationToken ct)
    {
        var formValues = new Dictionary<int, string?>();
        foreach (var fid in ReferenceFilterResolver.ControllingFids(settings))
        {
            var field = fields.FirstOrDefault(f => f.Fid == fid);
            if (field is null) continue;
            (bool Known, object? Value) controlling;
            if (field.TypeCode == "Lookup")
                controlling = await LookupValueAsync(field, fields, values, tableRepo, fieldRepo, recordRepo, lookupCache, ct);
            else if (values.TryGetValue(fid, out var value) && !PhysicalNaming.IsComputedTypeCode(field.TypeCode) && !IsCalculated(field))
                controlling = (true, value);
            else
                continue;
            if (controlling.Known) formValues[fid] = ReferenceWriteValidator.InvariantText(controlling.Value);
        }
        return formValues;
    }

    /// <summary>A controlling Lookup's value: the source field on the parent its Reference points at. Unknown when that
    /// Reference is calculated (its parent isn't settled yet) or isn't among the values.</summary>
    private static async Task<(bool Known, object? Value)> LookupValueAsync(
        AppField lookup, IReadOnlyList<AppField> fields, IReadOnlyDictionary<long, object?> values,
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IRecordRepository recordRepo,
        Dictionary<string, (bool Known, object? Value)>? cache, CancellationToken ct)
    {
        if (FormulaTypeMap.ParseLookupSettings(lookup.Settings)?.ReferenceFid is not int refFid) return (false, null);
        if (fields.FirstOrDefault(f => f.Fid == refFid && f.TypeCode == "Reference") is not { } reference || IsCalculated(reference))
            return (false, null);
        if (!values.TryGetValue(refFid, out var refValue)) return (false, null);

        var key = lookup.Fid + "|" + ReferenceWriteValidator.InvariantText(refValue);
        if (cache is not null && cache.TryGetValue(key, out var cached)) return cached;
        var result = await ReferenceWriteValidator.LookupValueAsync(lookup, fields, values, null, NoOverrides,
            tableRepo, fieldRepo, recordRepo, ct);
        if (cache is not null) cache[key] = result;
        return result;
    }

    private static readonly IReadOnlyDictionary<long, object?> NoOverrides = new Dictionary<long, object?>();

    private static bool IsCalculated(AppField field) => IsCalculatedField(field);

    /// <summary>True when a write sets one of the filter's controlling fields (or, for a controlling Lookup, the Reference
    /// it pulls through): the parent must be judged again even when the formula's result doesn't change.</summary>
    private static bool ControllingFieldWritten(ReferenceSettings settings, IReadOnlyList<AppField> fields, IReadOnlyCollection<long> writtenFids)
    {
        if (!ReferenceFilterResolver.HasFilter(settings)) return false;
        foreach (var fid in ReferenceFilterResolver.ControllingFids(settings))
        {
            if (writtenFids.Contains(fid)) return true;
            if (fields.FirstOrDefault(f => f.Fid == fid) is { TypeCode: "Lookup" } lookup
                && FormulaTypeMap.ParseLookupSettings(lookup.Settings)?.ReferenceFid is int refFid
                && writtenFids.Contains(refFid))
                return true;
        }
        return false;
    }

    /// <summary>Why <paramref name="storedExpression"/> can't decide a Reference's parent, or null when it can. The formula runs
    /// while a record is saved, on the values being saved, so it may read only the record's own stored fields: not another
    /// Formula, Lookup, Summary or Reference (their values are worked out afterwards, from the saved record), not a field
    /// chosen per record, and not the Reference itself.</summary>
    public static string? FindProblem(
        FormulaEngine engine, IReadOnlyList<AppField> fields, AppField reference, string storedExpression, FormulaType expected,
        PowerBase.Formula.Binding.ITableAliasSchema? aliasSchema = null)
    {
        var compiled = engine.Compile(storedExpression, new AppFieldSchema(fields), expected, aliasSchema);
        if (compiled.HasErrors)
        {
            var first = compiled.Diagnostics.FirstOrDefault(d => d.Severity == PowerBase.Formula.Diagnostics.FormulaSeverity.Error);
            return first is null ? "The formula has errors." : $"The formula has an error: {first.Message}";
        }
        if (compiled.UsesDynamicFieldReference)
            return "The formula reads a field chosen per record, so it can't decide a parent.";

        foreach (var fid in compiled.ReferencedFieldIds)
        {
            var field = fields.FirstOrDefault(f => f.Fid == fid);
            if (field is null) continue;
            var name = string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label;
            if (field.Id == reference.Id)
                return "The formula can't read this field itself.";
            if (field.TypeCode == "Reference" || PhysicalNaming.IsComputedTypeCode(field.TypeCode))
                return $"The formula reads '{name}', whose value is worked out after a record is saved. Use only fields that hold what the user types.";
        }
        return null;
    }

    /// <summary>The parent Record ID (null: none) for every row, from the Reference's formula. Used when a Reference becomes
    /// calculated, to give the records it already has their parents. Each row is evaluated on its stored values; the keys the
    /// formula returns are looked up in the parent in a few batches (not one query per record).</summary>
    public static async Task<Dictionary<long, long?>> ResolveRowsAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        ReferenceSettings settings,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRelationshipRepository? relRepo,
        FormulaEngine engine,
        CancellationToken ct,
        ReferenceFilterUsers? users = null,
        Dictionary<long, string>? keyTextByRow = null,
        TimeZoneInfo? timeZone = null,
        string? dateFormat = null)
    {
        var parentIdByRow = new Dictionary<long, long?>(rows.Count);
        // Made from a Lookup: each row's key is the Lookup's value (read once per parent of the Lookup's own Reference).
        var lookup = settings.SourceLookupFid is not null ? SourceLookupOf(settings, fields) : null;
        if (settings.SourceLookupFid is not null && lookup is null) return parentIdByRow;
        var lookupRefFid = lookup is null ? null : FormulaTypeMap.ParseLookupSettings(lookup.Settings)?.ReferenceFid;
        var lookupRefField = lookupRefFid is int lrf ? fields.FirstOrDefault(f => f.Fid == lrf) : null;
        var lookupValues = new Dictionary<string, (bool Known, object? Value)>();
        CompiledFormula? compiled = null;
        if (lookup is null && string.IsNullOrWhiteSpace(settings.FormulaExpression))
        {
            // An empty formula (Change Type to a formula type starts one): every record has no parent until a formula is saved.
            foreach (var row in rows)
                if (row.TryGetValue("Id", out var emptyId) && emptyId is not null) parentIdByRow[Convert.ToInt64(emptyId)] = null;
            return parentIdByRow;
        }
        if (lookup is null)
        {
            var expected = FormulaTypeMap.ParseExpected(settings.FormulaResultType) ?? FormulaType.Text;
            var aliasSchema = await AppTableAliasSchema.BuildAsync(tableRepo, table.AppId, ct);
            compiled = engine.Compile(settings.FormulaExpression!, new AppFieldSchema(fields), expected, aliasSchema);
            if (compiled.HasErrors) return parentIdByRow;
        }

        var parent = await tableRepo.GetByIdAsync(settings.ParentTableId!.Value, ct);
        var rel = settings.RelationshipId is long relId && relRepo is not null ? await relRepo.GetByIdAsync(relId, ct) : null;
        var parentFields = await fieldRepo.ListByTableAsync(parent.Id, ct);
        var key = KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields);

        var fidToColumn = fields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value, f => PhysicalNaming.GetPhysicalColumnName(f));
        var crossTable = new CrossTableQueryContext(tableRepo, fieldRepo, recordRepo, table);
        var options = new EvaluationOptions { TableId = table.PublicId.ToString(), UtcNow = DateTime.UtcNow, TimeZone = timeZone ?? TimeZoneInfo.Utc, DateFormat = dateFormat };

        // Each row's key (typed for the parent's key column), then one lookup per batch of distinct keys.
        var typedKeyByRow = new Dictionary<long, object>();
        foreach (var row in rows)
        {
            if (!row.TryGetValue("Id", out var idValue) || idValue is null) continue;
            var rowId = Convert.ToInt64(idValue);
            parentIdByRow[rowId] = null;

            string? keyText;
            if (lookup is not null)
            {
                if (lookupRefField is null) continue;
                var refValue = row.TryGetValue(PhysicalNaming.GetPhysicalColumnName(lookupRefField), out var rv) && rv is not DBNull ? rv : null;
                var lookupValue = await LookupValueAsync(lookup, fields, new Dictionary<long, object?> { [lookupRefFid!.Value] = refValue },
                    tableRepo, fieldRepo, recordRepo, lookupValues, ct);
                if (!lookupValue.Known) continue;
                keyText = KeyText(lookupValue.Value);
            }
            else
            {
                var context = new CrossTableRecordContext(new StructuredValueContext(new RowRecordContext(row, fidToColumn), fields), crossTable);
                try { keyText = KeyText(FormulaRawValue.ToRaw(engine.Evaluate(compiled!, context, options))); }
                catch (FormulaEvaluationException) { continue; }
            }
            if (keyTextByRow is not null && !string.IsNullOrWhiteSpace(keyText)) keyTextByRow[rowId] = keyText;
            if (KeyFieldResolver.ConvertToColumnType(key, keyText) is { } typed) typedKeyByRow[rowId] = typed;
        }

        var parentIdByKey = await ParentIdsByKeyAsync(parent, key, typedKeyByRow.Values, recordRepo, ct);

        foreach (var (rowId, typedKey) in typedKeyByRow)
            if (parentIdByKey.TryGetValue(typedKey, out var found)) parentIdByRow[rowId] = found;

        // A parent the Reference's dropdown filter would not offer for that record is not linked (no parent), as for a single
        // save. The filter depends on the parent and on the record's controlling values, so each distinct pair is judged once.
        if (ReferenceFilterResolver.HasFilter(settings))
        {
            var rowById = rows.Where(r => r.TryGetValue("Id", out var id) && id is not null)
                .ToDictionary(r => Convert.ToInt64(r["Id"]));
            var verdicts = new Dictionary<string, bool>();
            var lookupCache = new Dictionary<string, (bool Known, object? Value)>();
            foreach (var (rowId, parentId) in parentIdByRow.Where(p => p.Value is not null).ToList())
            {
                var row = rowById[rowId];
                var rowValues = new Dictionary<long, object?>();
                foreach (var (fid, column) in fidToColumn)
                    if (row.TryGetValue(column, out var v)) rowValues[fid] = v is DBNull ? null : v;
                var formValues = await ControllingValuesAsync(settings, fields, rowValues, tableRepo, fieldRepo, recordRepo, lookupCache, ct);
                var signature = parentId + "|" + string.Join("|", formValues.OrderBy(kv => kv.Key)
                    .Select(kv => kv.Key + "=" + (kv.Value ?? "\0null")));
                if (!verdicts.TryGetValue(signature, out var allowed))
                    verdicts[signature] = allowed = await PassesFilterAsync(settings, fields, parent, parentFields, parentId!.Value,
                        formValues, tableRepo, fieldRepo, recordRepo, relRepo, users, ct);
                if (!allowed) parentIdByRow[rowId] = null;
            }
        }
        return parentIdByRow;
    }

    /// <summary>
    /// Works the calculated References out again for records a bulk write stored without running their formulas (file
    /// imports, mass update, Power Flows creates, bulk upserts, Copy Records), and writes the parents that changed. Call it
    /// AFTER the write has committed: the column is set on its own connection. Whatever the bulk write put into a calculated
    /// Reference is replaced by what its formula returns.
    /// <para><paramref name="writtenFids"/>: the fields the write set. A Reference is recalculated when its formula reads one of
    /// them, reads a field chosen per record, or the Reference itself was written. Null = new records: every one is worked out.</para>
    /// Returns the number of records whose parent changed; when some did, the field is pushed to the search index again.
    /// </summary>
    public static async Task<int> RecalculateRecordsAsync(
        AppTable table,
        IReadOnlyList<AppField> fields,
        IReadOnlyCollection<long> recordIds,
        IReadOnlyCollection<long>? writtenFids,
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IRecordRepository recordRepo,
        IRelationshipRepository? relRepo,
        FormulaEngine engine,
        IMessagePublisher? publisher,
        IQueryContext? queryContext,
        CancellationToken ct,
        ISearchFieldJobs? fieldJobs = null,
        ReferenceFilterUsers? users = null,
        string? dateFormat = null)
    {
        var calculated = CalculatedFields(fields);
        if (calculated.Count == 0 || recordIds.Count == 0) return 0;

        var schema = new AppFieldSchema(fields);
        var aliasSchema = await AppTableAliasSchema.BuildAsync(tableRepo, table.AppId, ct);
        var total = 0;
        foreach (var (field, settings) in calculated)
        {
            var fid = (long)field.Fid!.Value;
            if (writtenFids is not null && !writtenFids.Contains(fid) && settings.SourceLookupFid is not null)
            {
                if (SourceLookupOf(settings, fields) is not { } lookup
                    || (!LookupInputWritten(lookup, writtenFids) && !ControllingFieldWritten(settings, fields, writtenFids))) continue;
            }
            else if (writtenFids is not null && !writtenFids.Contains(fid))
            {
                var expected = FormulaTypeMap.ParseExpected(settings.FormulaResultType) ?? FormulaType.Text;
                var compiled = engine.Compile(settings.FormulaExpression!, schema, expected, aliasSchema);
                if (compiled.HasErrors) continue;
                if (!compiled.UsesDynamicFieldReference && !compiled.ReferencedFieldIds.Any(writtenFids.Contains)
                    && !ControllingFieldWritten(settings, fields, writtenFids)) continue;
            }

            var changed = 0;
            foreach (var chunk in recordIds.Distinct().Chunk(1000))
            {
                var rows = await recordRepo.GetRowsByIdsAsync(table, fields, chunk, ct);
                if (rows.Count == 0) continue;
                var keyTexts = new Dictionary<long, string>();
                var parentIdByRow = await ResolveRowsAsync(table, fields, settings, rows.Values.ToList(),
                    tableRepo, fieldRepo, recordRepo, relRepo, engine, ct, users, keyTexts, dateFormat: dateFormat);
                changed += await recordRepo.SetReferenceColumnAsync(table, field, parentIdByRow, ct);
                await WriteOriginalsAsync(table, OriginalFieldOf(settings, fields), parentIdByRow, keyTexts, recordRepo, ct);
            }
            if (changed > 0)
                await PowerBase.Application.Search.SearchFieldReindex.RequestAsync(publisher, queryContext, table, field, ct, fieldJobs);
            total += changed;
        }
        return total;
    }

    /// <summary>The calculated Reference's hidden "(original)" field (<see cref="ReferenceSettings.OriginalFid"/>), when it has one.</summary>
    public static AppField? OriginalFieldOf(ReferenceSettings settings, IReadOnlyList<AppField> fields) =>
        settings.OriginalFid is int fid ? fields.FirstOrDefault(f => f.Fid == fid && !f.IsDeleted) : null;

    /// <summary>Keeps the "(original)" field of rows worked out in bulk in step with their formula: the formula's value where no
    /// parent was found, blank where one was (or the formula returned nothing). Encrypted like any stored value of the field.</summary>
    public static async Task<int> WriteOriginalsAsync(
        AppTable table, AppField? original, IReadOnlyDictionary<long, long?> parentIdByRow, IReadOnlyDictionary<long, string> keyTextByRow,
        IRecordRepository recordRepo, CancellationToken ct)
    {
        if (original is null || parentIdByRow.Count == 0) return 0;
        var plain = new Dictionary<long, string>();
        foreach (var (rowId, parentId) in parentIdByRow)
            if (parentId is null && keyTextByRow.TryGetValue(rowId, out var text)) plain[rowId] = text;
        var stored = plain.Count == 0 ? plain : await recordRepo.EncryptColumnTextsAsync(table, original, plain, ct);
        var values = parentIdByRow.Keys.ToDictionary(id => id, id => stored.TryGetValue(id, out var v) ? v : null);
        return await recordRepo.SetTextColumnAsync(table, original, values, ct);
    }

    /// <summary>The parent Record ID for each typed key value (<see cref="KeyFieldResolver.ConvertToColumnType"/>), read in batches of
    /// 1000 distinct keys. Keys are compared as the database's key match does (<see cref="KeyValueComparer"/>: text ignoring case);
    /// when two parents share a key the first one found is used. A key no parent has is left out.</summary>
    internal static async Task<Dictionary<object, long>> ParentIdsByKeyAsync(
        AppTable parent, AppField? key, IEnumerable<object> typedKeys, IRecordRepository recordRepo, CancellationToken ct)
    {
        var parentIdByKey = new Dictionary<object, long>(KeyValueComparer.Instance);
        foreach (var batch in typedKeys.Distinct().Chunk(1000))
            foreach (var (typedKey, parentId) in await recordRepo.GetIdsByColumnValuesAsync(parent, KeyFieldResolver.ColumnName(key), batch, ct))
                parentIdByKey.TryAdd(typedKey, parentId);
        return parentIdByKey;
    }

    /// <summary>The formula's result as the culture-independent key text used to look a parent up.</summary>
    internal static string? KeyText(object? raw) => raw switch
    {
        null => null,
        DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        // A formula timestamp arrives as UTC text with a Z (FormulaRawValue); the key column holds the instant as UTC, so the key is that
        // same wall clock without the Z, as it was before timestamps carried one.
        string t when t.Length == 20 && t[^1] == 'Z' && DateTime.TryParseExact(t, "yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var instant)
            => instant.TimeOfDay == TimeSpan.Zero ? instant.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : instant.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        // A stored Number reads back as DECIMAL(18,4) (2.0000): without trailing zeros, so it matches a Record ID# key (2) or a
        // Text key ("2") the same way the value typed into a form does.
        decimal m => m.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture),
        double n => n.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture),
        _ => KeyFieldResolver.FormatForSubmit(raw).Trim(),
    };

    /// <summary>The Record ID of the parent whose key equals <paramref name="keyText"/>, or null when no parent has it.
    /// The key is matched strictly as a key (never as a Record ID, even when it looks like a number): the parent's display
    /// key for this relationship, else the table's key, else its Record ID# itself.</summary>
    private static async Task<long?> FindParentRecordIdAsync(
        AppTable parent, Relationship? rel, IReadOnlyList<AppField> parentFields, string keyText,
        IRecordRepository recordRepo, CancellationToken ct)
    {
        var key = KeyFieldResolver.ResolveDisplayKey(rel, parent, parentFields);

        var typed = KeyFieldResolver.ConvertToColumnType(key, keyText);
        if (typed is null) return null;

        var matches = await recordRepo.GetIdsByColumnValuesAsync(parent, KeyFieldResolver.ColumnName(key), [typed], ct);
        return matches.Count > 0 ? matches.Values.First() : null;
    }
}

/// <summary>Compares two parent key values as the database's key match does: text ignoring case (SQL Server's default
/// collation, and how a single save finds its parent), anything else (numbers, dates) by value.</summary>
internal sealed class KeyValueComparer : IEqualityComparer<object>
{
    public static readonly KeyValueComparer Instance = new();

    public new bool Equals(object? x, object? y) => x is string a && y is string b
        ? string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)
        : object.Equals(x, y);

    public int GetHashCode(object obj) => obj is string s
        ? StringComparer.OrdinalIgnoreCase.GetHashCode(s.Trim())
        : obj.GetHashCode();
}
