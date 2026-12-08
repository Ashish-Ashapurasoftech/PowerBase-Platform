using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text.Json;
using PowerBase.Application.Common.Diagnostics;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Domain.ValueObjects;
using PowerBase.Formula;
using PowerBase.Formula.Binding;
using PowerBase.Formula.Evaluation;
using PowerBase.Formula.Types;

namespace PowerBase.Application.Formulas;

/// <summary>
/// Compute-on-read projector. Compiles each Formula field once per call (cached for
/// the request) and evaluates it per row. Runtime errors fail soft to null so a
/// single bad formula never breaks a record listing.
/// </summary>
public sealed class FormulaProjector : IFormulaProjector
{
    private static readonly IReadOnlyDictionary<long, object?> EmptyMap = new Dictionary<long, object?>();

    /// <summary>Most passes over a batch for its cross-table calls: one to note them, one more for each call that feeds another
    /// (<c>GetFieldValues(GetRecords(…))</c> needs the ids first), then a last one for anything still unanswered.</summary>
    private const int MaxCrossTableRounds = 4;

    private readonly FormulaEngine _engine;
    private readonly IQueryContext _queryContext;
    private readonly IFormulaRuntimeContext _runtime;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IAppRepository _appRepo;
    private readonly IAppVariableRepository? _variableRepo;
    private readonly FormulaUserDirectory? _users;
    private readonly IAppUserRepository? _appUserRepo;
    private readonly IAppRoleRepository? _appRoleRepo;
    private readonly ILogger<FormulaProjector>? _logger;

    /// <summary>App id → public id. Immutable, so kept for this projector's lifetime (one request or job scope): a report run reads it
    /// once instead of once per batch.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Guid> _appPublicIds = new();
    // An app's time zone, kept like its public id for this projector's lifetime (the request or job scope). A zone change is a write that
    // starts a new request, so a stale zone cannot outlive the scope that read it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TimeZoneInfo> _appZones = new();
    // An app's formula date format (from its Formatting settings), kept like its zone; null = ISO.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string?> _appDateFormats = new();
    private PreloadedVariables? _preloadedVariables;
    private int _crossTableBudgetExhausted;
    private int _crossTableRowCapHit;

    public FormulaProjector(
        FormulaEngine engine, IQueryContext queryContext, IFormulaRuntimeContext runtime,
        IAppTableRepository tableRepo, IAppFieldRepository fieldRepo, IRecordRepository recordRepo,
        IAppRepository appRepo, IAppVariableRepository? variableRepo = null, IUserRepository? userRepo = null,
        IAppUserRepository? appUserRepo = null, IAppRoleRepository? appRoleRepo = null,
        ILogger<FormulaProjector>? logger = null)
    {
        _logger = logger;
        _appUserRepo = appUserRepo;
        _appRoleRepo = appRoleRepo;
        _variableRepo = variableRepo;
        _users = userRepo is null ? null : new FormulaUserDirectory(userRepo);
        _engine = engine;
        _queryContext = queryContext;
        _runtime = runtime;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _recordRepo = recordRepo;
        _appRepo = appRepo;
    }

    public IReadOnlyList<IReadOnlyDictionary<long, object?>> Project(
        IReadOnlyList<AppField> fields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<IReadOnlyDictionary<long, object?>>? seed = null,
        AppTable? table = null)
    {
        var formulaFields = FormulaFieldsOf(fields);
        if ((formulaFields.Count == 0 && !HasButtonFormulas(fields)) || rows.Count == 0)
            return seed ?? rows.Select(_ => EmptyMap).ToList();

        var schema = new AppFieldSchema(fields);
        var variableSchema = StageProfile.Time("formula.0 load app variables", () => LoadVariableSchema(fields, formulaFields, table));

        var compiled = CompileFormulas(formulaFields, schema, variableSchema);

        var compiledDict = compiled.ToDictionary(c => c.Fid);
        var sorted = new List<(long Fid, CompiledFormula? Formula)>(compiled.Count);
        var visited = new HashSet<long>();
        var visiting = new HashSet<long>();

        // Whether formula `start` reads formula `target`, directly or through other formulas.
        bool ReadsTransitively(long start, long target)
        {
            var seen = new HashSet<long>();
            var pending = new Stack<long>();
            pending.Push(start);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (!seen.Add(current) || !compiledDict.TryGetValue(current, out var node) || node.Formula is null) continue;
                foreach (var dep in node.Formula.ReferencedFieldIds)
                {
                    if (dep == target) return true;
                    pending.Push(dep);
                }
            }
            return false;
        }

        void Visit(long fid)
        {
            if (visited.Contains(fid)) return;
            if (visiting.Contains(fid)) return;

            visiting.Add(fid);

            if (compiledDict.TryGetValue(fid, out var item))
            {
                if (item.Formula != null)
                {
                    foreach (var depFid in item.Formula.ReferencedFieldIds)
                    {
                        Visit(depFid);
                    }

                    // A formula that reads a field chosen per record can't list what it depends on, so it
                    // runs after every plain formula — except any that read its own result back.
                    if (item.Formula.UsesDynamicFieldReference)
                    {
                        foreach (var (otherFid, other) in compiledDict)
                        {
                            if (otherFid != fid && other.Formula is { UsesDynamicFieldReference: false } && !ReadsTransitively(otherFid, fid))
                                Visit(otherFid);
                        }
                    }
                }

                visiting.Remove(fid);
                visited.Add(fid);
                sorted.Add(item);
            }
            else
            {
                visiting.Remove(fid);
                visited.Add(fid);
            }
        }

        foreach (var item in compiled)
        {
            Visit(item.Fid);
        }

        EvaluationOptions options;
        using (StageProfile.Begin("formula.a build options"))
            options = BuildOptions(table, fields);
        // Shared across rows so cross-table (GetRecords/…) metadata is resolved once and budgeted.
        var crossTable = new CrossTableQueryContext(_tableRepo, _fieldRepo, _recordRepo, table, logger: _logger, batched: true);
        var fidToColMap = FidToColumn(fields);

        // UserToName/UserToEmail need the user directory, not just the id a record stores. Load every user the
        // formulas read in one query up front instead of one blocking lookup per row. Already cached when the caller used
        // ProjectAsync: that awaits the same load before the synchronous evaluation starts.
        using (StageProfile.Begin("formula.b prefetch users"))
            _users?.Prefetch(UserCells(compiled, fields, fidToColMap, rows));

        // ── Compile ActionButton formula label/color once, reuse per row ────────────
        // Uses the same schema so formulas can reference any field on this table.
        // Compiled once here; evaluated inside the row loop below.
        var JsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var compiledButtonSlots = new List<(long Fid, CompiledFormula? Label, CompiledFormula? Color)>();
        foreach (var f in fields.Where(f => f.Fid.HasValue && PhysicalNaming.IsActionButtonTypeCode(f.TypeCode) && !string.IsNullOrWhiteSpace(f.Settings)))
        {
            ActionButtonSettings? bs = null;
            try { bs = JsonSerializer.Deserialize<ActionButtonSettings>(f.Settings!, JsonOpts); } catch { }
            if (bs is null) continue;

            var labelFid = (long)f.Fid!.Value;
            CompiledFormula? labelComp = null;
            CompiledFormula? colorComp = null;

            if (bs.ButtonLabel?.Kind == ValueSourceKinds.Formula && !string.IsNullOrWhiteSpace(bs.ButtonLabel.Formula))
            {
                var c = CompiledFormulaCache.GetOrCompile(_engine, bs.ButtonLabel.Formula!, schema, FormulaType.Text);
                if (!c.HasErrors) labelComp = c;
            }
            if (bs.ButtonColor?.Kind == ValueSourceKinds.Formula && !string.IsNullOrWhiteSpace(bs.ButtonColor.Formula))
            {
                var c = CompiledFormulaCache.GetOrCompile(_engine, bs.ButtonColor.Formula!, schema, FormulaType.Text);
                if (!c.HasErrors) colorComp = c;
            }

            if (labelComp is not null || colorComp is not null)
                compiledButtonSlots.Add((labelFid, labelComp, colorComp));
        }

        // Worked out once per batch: a context per row that re-derived it walked every field of the table (and parsed each Lookup's
        // settings) for every row, which cost about 9x the formula evaluation itself.
        var structuredKinds = StructuredValueContext.KindsOf(fields);

        // A formula error fails soft to null. In a recording pass a call answered with a placeholder can make a formula fail in ways the
        // real answer would not, so any error after one is tolerated there (that pass's values are discarded); every other error is as before.
        bool Tolerated(Exception ex) =>
            ex is FormulaEvaluationException || (crossTable.PlaceholderServed && ex is not OperationCanceledException);

        List<IReadOnlyDictionary<long, object?>> RunRows()
        {
            var output = new List<IReadOnlyDictionary<long, object?>>(rows.Count);

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var ctx = new StructuredValueContext(new RowRecordContext(row, fidToColMap), structuredKinds);
                // Seed with relational (Lookup/Summary) values so the final map carries them through
                // AND formulas can reference a lookup's value.
                var map = seed != null && i < seed.Count
                    ? new Dictionary<long, object?>(seed[i])
                    : new Dictionary<long, object?>(sorted.Count);
                var projCtx = new ProjectorRecordContext(ctx, map);
                var evalCtx = new CrossTableRecordContext(projCtx, crossTable);

                foreach (var (fid, formula) in sorted)
                {
                    // A formula the seed already holds is its stored value (c_, seeded by RelationalProjector): kept, not worked out again.
                    if (seed != null && i < seed.Count && seed[i].ContainsKey(fid)) continue;
                    object? value = null;
                    if (formula is not null)
                    {
                        crossTable.ResetPlaceholderFlag();
                        try { value = FormulaRawValue.ToRaw(_engine.Evaluate(formula, evalCtx, options)); }
                        catch (Exception ex) when (Tolerated(ex)) { value = null; }
                    }
                    map[fid] = value;
                }

                // ── ActionButton formula label/color ─────────────────────────────────────
                // Evaluate ButtonLabel.Formula and ButtonColor.Formula for each ActionButton
                // field so the frontend can render the correct label and colour without knowing
                // how to run the formula engine itself.  Results land in synthetic keys
                // "{fid}__label" / "{fid}__color" which RecordResult.FromRow forwards through
                // to the API response.  Failures fail-soft to null (identical behaviour to
                // every other formula evaluation in this projector).
                foreach (var (buttonFid, labelFormula, colorFormula) in compiledButtonSlots)
                {
                    if (labelFormula is not null)
                    {
                        object? lv = null;
                        crossTable.ResetPlaceholderFlag();
                        try { lv = FormulaRawValue.ToRaw(_engine.Evaluate(labelFormula, evalCtx, options)); }
                        catch (Exception ex) when (Tolerated(ex)) { lv = null; }
                        map[buttonFid] = lv;                          // overwrite with computed value
                        map[-(buttonFid * 2 + 1)] = lv;              // synthetic label slot
                    }
                    if (colorFormula is not null)
                    {
                        object? cv = null;
                        crossTable.ResetPlaceholderFlag();
                        try { cv = FormulaRawValue.ToRaw(_engine.Evaluate(colorFormula, evalCtx, options)); }
                        catch (Exception ex) when (Tolerated(ex)) { cv = null; }
                        map[-(buttonFid * 2 + 2)] = cv;              // synthetic color slot
                    }
                }

                output.Add(map);
            }
            return output;
        }

        // Cross-table calls (GetRecords, GetRecordByUniqueField, GetRecord, GetFieldValues, SumValues) used to be one blocking query per
        // row per call under a 500-query budget, so a batch past 500 such rows got empty values for the rest. Now the batch is evaluated
        // in a recording pass first: each call is answered with an empty placeholder and noted; every noted request is then run at once
        // (identical ones once, lookups by id as one query per table, the rest side by side, each reading only the columns it needs) and
        // the batch is evaluated again with the answers in hand. A formula that feeds one call's result into another takes one more
        // round. A batch with no cross-table call has nothing noted, so its first pass is the real one and nothing is evaluated twice.
        List<IReadOnlyDictionary<long, object?>> result;
        for (var round = 1; ; round++)
        {
            crossTable.BeginRecording();
            result = RunRows();
            if (!crossTable.HasPending) break;                    // every call was answered: this pass holds the real values
            if (round >= MaxCrossTableRounds || !crossTable.ExecutePending())
            {
                // Nothing more can be prefetched: one last pass where a call still unanswered is made on its own, as before.
                crossTable.EndRecording();
                result = RunRows();
                break;
            }
        }
        crossTable.EndRecording();
        NoteCrossTableLimits(crossTable);
        return result;
    }

    /// <summary>True once any <see cref="Project"/> of this projector (one request or job scope) had a cross-table call refused because
    /// its query budget was spent: some formula values were computed from nothing, not from the other table.</summary>
    public bool CrossTableBudgetExhausted => Volatile.Read(ref _crossTableBudgetExhausted) != 0;

    /// <summary>True once any <see cref="Project"/> of this projector had a cross-table query cut at
    /// <see cref="CrossTableQueryContext.MaxRowsPerQuery"/> records: some formula values were computed from a partial read.</summary>
    public bool CrossTableRowCapHit => Volatile.Read(ref _crossTableRowCapHit) != 0;

    /// <inheritdoc />
    public bool CrossTableIncomplete => CrossTableBudgetExhausted || CrossTableRowCapHit;

    private void NoteCrossTableLimits(CrossTableQueryContext crossTable)
    {
        if (crossTable.BudgetExhausted) Volatile.Write(ref _crossTableBudgetExhausted, 1);
        if (crossTable.RowCapHit) Volatile.Write(ref _crossTableRowCapHit, 1);
    }

    /// <summary>
    /// <see cref="Project"/> for a caller that can await: everything the evaluation would otherwise wait for with a blocking call
    /// (the app's public id, its variables, the directory entries of the users the formulas read) is loaded first, asynchronously, and
    /// the synchronous evaluation then runs on what is already in memory. The evaluator itself is synchronous, so this is how a batch
    /// avoids holding a thread while it waits for SQL or Redis.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyDictionary<long, object?>>> ProjectAsync(
        IReadOnlyList<AppField> fields,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<IReadOnlyDictionary<long, object?>>? seed = null,
        AppTable? table = null,
        CancellationToken ct = default)
    {
        await PrepareAsync(fields, rows, table, ct);
        return Project(fields, rows, seed, table);
    }

    private async Task PrepareAsync(IReadOnlyList<AppField> fields, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, AppTable? table, CancellationToken ct)
    {
        var formulaFields = FormulaFieldsOf(fields);
        if ((formulaFields.Count == 0 && !HasButtonFormulas(fields)) || rows.Count == 0) return;

        // An app's public id never changes, so once read it is kept for this projector's lifetime (the request or job scope).
        if (table is not null && !_appPublicIds.ContainsKey(table.AppId))
            _appPublicIds[table.AppId] = await StageProfile.TimeAsync("formula.p1 prefetch app public id", () => _appRepo.GetPublicIdByIdAsync(table.AppId, ct));
        if (table is not null && !_appZones.ContainsKey(table.AppId))
            _appZones[table.AppId] = AppTimeZone.ResolveOrUtc(await StageProfile.TimeAsync("formula.p1 prefetch app time zone", () => _appRepo.GetTimeZoneIdByIdAsync(table.AppId, ct)));
        if (table is not null && !_appDateFormats.ContainsKey(table.AppId))
            _appDateFormats[table.AppId] = FormulaDateFormat.ForApp((await _appRepo.GetByIdAsync(table.AppId, ct))?.Formatting);

        // Variables can change while a scope lives (a pipeline sets one, then re-reads), so they are handed to the very next Project
        // call only, never kept.
        IVariableSchema? variableSchema = null;
        if (_variableRepo is not null && UsesVariable(formulaFields))
        {
            var appId = table?.AppId ?? (await _tableRepo.GetByIdAsync(fields[0].AppTableId, ct)).AppId;
            var schema = new AppVariableSchema(await _variableRepo.ListAsync(appId, ct));
            _preloadedVariables = new PreloadedVariables(appId, schema);
            variableSchema = schema;
        }

        if (_users is null) return;
        var compiled = CompileFormulas(formulaFields, new AppFieldSchema(fields), variableSchema);
        using (StageProfile.Begin("formula.p2 prefetch users"))
            await _users.PrefetchAsync(UserCells(compiled, fields, FidToColumn(fields), rows), ct);
    }

    private static List<AppField> FormulaFieldsOf(IReadOnlyList<AppField> fields) =>
        fields.Where(f => f.Fid.HasValue && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings)).ToList();

    private static bool HasButtonFormulas(IReadOnlyList<AppField> fields) =>
        fields.Any(f => f.Fid.HasValue && PhysicalNaming.IsActionButtonTypeCode(f.TypeCode) && !string.IsNullOrWhiteSpace(f.Settings));

    private static bool UsesVariable(IReadOnlyList<AppField> formulaFields) =>
        formulaFields.Any(f =>
            FormulaTypeMap.ExpressionAndType(f.TypeCode, f.Settings) is { } et && NamesVariable(et.Expression));

    private static bool NamesVariable(string expression) =>
        expression.Contains("[" + VariableIdReference.Prefix, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<long, string> FidToColumn(IReadOnlyList<AppField> fields) =>
        fields.Where(f => f.Fid.HasValue).ToDictionary(f => (long)f.Fid!.Value, f => f.PhysicalColumnName ?? string.Empty);

    /// <summary>Compile each formula once; a formula with compile errors evaluates to null.</summary>
    private List<(long Fid, CompiledFormula? Formula)> CompileFormulas(IReadOnlyList<AppField> formulaFields, AppFieldSchema schema, IVariableSchema? variableSchema)
    {
        var compiled = new List<(long Fid, CompiledFormula? Formula)>(formulaFields.Count);
        foreach (var f in formulaFields)
        {
            CompiledFormula? formula = null;
            var exprAndType = FormulaTypeMap.ExpressionAndType(f.TypeCode, f.Settings);
            if (exprAndType is { } et)
            {
                // Cached across requests (FRM-01): the key holds the expression, the field list and the variables it binds against.
                var c = variableSchema is null or AppVariableSchema
                    ? CompiledFormulaCache.GetOrCompile(_engine, et.Expression, schema, et.Type, variableSchema as AppVariableSchema)
                    : _engine.Compile(et.Expression, schema, et.Type, variableSchema: variableSchema);
                formula = c.HasErrors ? null : c;
            }
            compiled.Add(((long)f.Fid!.Value, formula));
        }
        return compiled;
    }

    /// <summary>The app's variables, when any formula here names one. A saved formula names a variable by id
    /// ([var_5|Tax]), so a table with no such formula never pays for the lookup. Taken from the preceding
    /// <see cref="ProjectAsync"/> when it loaded them; read here, blocking, only for a caller that did not.</summary>
    private IVariableSchema? LoadVariableSchema(IReadOnlyList<AppField> fields, IReadOnlyList<AppField> formulaFields, AppTable? table)
    {
        if (_variableRepo is null) return null;
        if (!UsesVariable(formulaFields)) return null;

        var preloaded = Interlocked.Exchange(ref _preloadedVariables, null);
        if (preloaded is not null && (table is null || preloaded.AppId == table.AppId)) return preloaded.Schema;

        var appId = table?.AppId ?? Block(_tableRepo.GetByIdAsync(fields[0].AppTableId)).AppId;
        return new AppVariableSchema(Block(_variableRepo.ListAsync(appId)));
    }

    /// <summary>The variables of the app these fields belong to, for <see cref="GetFormulaDependencies"/>: null when there is no variable
    /// repository or they cannot be read — a formula that names one then fails to compile, and the answer becomes "unknown".
    /// Does not consume the variables <see cref="ProjectAsync"/> preloaded for the next <see cref="Project"/> call.</summary>
    private AppVariableSchema? TryLoadVariableSchema(IReadOnlyList<AppField> fields)
    {
        if (_variableRepo is null || fields.Count == 0) return null;
        try
        {
            var appId = Block(_tableRepo.GetByIdAsync(fields[0].AppTableId)).AppId;
            return new AppVariableSchema(Block(_variableRepo.ListAsync(appId)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "[FormulaDependencies] the app's variables could not be read: formulas that name one count as unknown");
            return null;
        }
    }

    private sealed record PreloadedVariables(long AppId, AppVariableSchema Schema);

    /// <summary>
    /// The fields the formulas (and, transitively, the formulas they read) need, or <c>null</c> — "unknown, keep every field" — when
    /// that cannot be listed up front: a formula that picks a field per record, or ANY formula that does not compile. A compile error
    /// is never read as "reads nothing": a formula that names an app variable (<c>[var_5|Tax]</c>) fails to compile without the variables,
    /// so it is compiled with the app's variable schema, exactly as <see cref="Project"/> does, and a formula that still does not
    /// compile (or whose variables could not be loaded) makes the whole answer "unknown" so report pruning cannot drop an input.
    /// </summary>
    public IReadOnlySet<long>? GetFormulaDependencies(IReadOnlyList<AppField> fields, IEnumerable<long> formulaFids)
    {
        var schema = new AppFieldSchema(fields);
        var formulaByFid = fields
            .Where(f => f.Fid.HasValue && FormulaTypeMap.IsFormulaComputed(f.TypeCode, f.Settings))
            .ToDictionary(f => (long)f.Fid!.Value);
        var result = new HashSet<long>();
        var pending = new Stack<long>(formulaFids);
        AppVariableSchema? variables = null;
        var variablesLoaded = false;
        while (pending.Count > 0)
        {
            var fid = pending.Pop();
            if (!result.Add(fid) || !formulaByFid.TryGetValue(fid, out var field)) continue;
            var exprAndType = FormulaTypeMap.ExpressionAndType(field.TypeCode, field.Settings);
            // Project() gives a formula with no expression the value null without reading anything: it needs no other field.
            if (exprAndType is not { } et)
            {
                _logger?.LogWarning("[FormulaDependencies] formula {Fid} has no readable expression: it reads nothing", fid);
                continue;
            }
            // The app's variables are read (once per call) only when a formula in this walk names one.
            if (!variablesLoaded && NamesVariable(et.Expression))
            {
                variablesLoaded = true;
                variables = TryLoadVariableSchema(fields);
            }
            var compiled = CompiledFormulaCache.GetOrCompile(_engine, et.Expression, schema, et.Type, variables);
            if (compiled.HasErrors)
            {
                _logger?.LogWarning("[FormulaDependencies] formula {Fid} does not compile: its reads are unknown, so every field is kept", fid);
                return null;
            }
            // A field chosen per record can't be listed up front — the same "unknown, project everything" answer.
            if (compiled.UsesDynamicFieldReference)
            {
                _logger?.LogWarning("[FormulaDependencies] formula {Fid} picks a field per record: its reads cannot be listed", fid);
                return null;
            }
            foreach (var dep in compiled.ReferencedFieldIds) pending.Push(dep);
        }
        return result;
    }

    /// <summary>Every cell of the User / MultiUser fields the formulas read (all of them when a formula picks a field per record),
    /// so the directory can load all the users of a batch in one query.</summary>
    private static IEnumerable<object?> UserCells(
        IReadOnlyList<(long Fid, CompiledFormula? Formula)> compiled, IReadOnlyList<AppField> fields,
        IReadOnlyDictionary<long, string> fidToColMap, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var anyDynamic = compiled.Any(c => c.Formula is { UsesDynamicFieldReference: true });
        var referenced = compiled.Where(c => c.Formula is not null).SelectMany(c => c.Formula!.ReferencedFieldIds).ToHashSet();
        var fieldTypes = FormulaTypeMap.FieldTypesByFid(fields);

        foreach (var (fid, type) in fieldTypes)
        {
            if (type is not (FormulaType.User or FormulaType.UserList)) continue;
            if (!anyDynamic && !referenced.Contains(fid)) continue;
            // Same column resolution as RowRecordContext: the mapped physical column, else f_{fid}.
            var col = fidToColMap.TryGetValue(fid, out var mapped) && mapped.Length > 0 ? mapped : PhysicalNaming.ColumnName((int)fid);
            foreach (var row in rows) yield return row.TryGetValue(col, out var v) ? v : null;
        }
    }

    private EvaluationOptions BuildOptions(AppTable? table, IReadOnlyList<AppField> fields) => new()
    {
        UtcNow = DateTime.UtcNow,
        TimeZone = table is null ? TimeZoneInfo.Utc : AppZone(table.AppId),
        UserLookup = _users is null ? null : _users.Lookup,
        FieldTypes = FormulaTypeMap.FieldTypesByFid(fields),
        CurrentUserRoles = RolesOf(table, _queryContext.UserId),
        UserRolesOf = _appUserRepo is null || _appRoleRepo is null || table is null
            ? null
            : userId => long.TryParse(userId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? LoadRoles(table.AppId, id) : Array.Empty<RoleRef>(),
        CurrentUser = _queryContext.UserId > 0
            ? new UserRef(_queryContext.UserId.ToString(CultureInfo.InvariantCulture), _queryContext.UserEmail, _queryContext.UserName)
            : null,
        // AppID()/Dbid() surface route-usable identifiers (publicIds), so URL-formula fields can
        // build links like /app/{AppId}/tables/{Dbid()}/records/new. Read once per app and kept: ProjectAsync loads it
        // without blocking, and only a caller that did not, or an app not seen yet, waits for it here.
        AppId = table is null ? string.Empty : AppPublicId(table.AppId).ToString(),
        // Dates written as text (ToText, '&') follow the app's date format, as in Quickbase.
        DateFormat = table is null ? null : AppDateFormat(table.AppId),
        TableId = table?.PublicId.ToString() ?? string.Empty,
        UrlRoot = _runtime.UrlRoot,
        ReturnUrl = _runtime.ReturnUrl,
    };

    /// <summary>The roles of a user in the table's app, for <c>UserRoles()</c>; looked up only when a formula calls it.</summary>
    private Func<IReadOnlyList<RoleRef>>? RolesOf(AppTable? table, long userId)
    {
        if (_appUserRepo is null || _appRoleRepo is null || table is null || userId <= 0) return null;
        IReadOnlyList<RoleRef>? loaded = null;
        return () => loaded ??= LoadRoles(table.AppId, userId);
    }

    private IReadOnlyList<RoleRef> LoadRoles(long appId, long userId)
    {
        var roleIds = Block(_appUserRepo!.GetUserAppRoleIdsAsync(appId, userId)).ToHashSet();
        return Block(_appRoleRepo!.ListDetailsByAppIdAsync(appId))
            .Where(r => roleIds.Contains(r.Id))
            .Select(r => new RoleRef(r.PublicId.ToString(), r.Name))
            .ToList();
    }

    private Guid AppPublicId(long appId)
    {
        if (_appPublicIds.TryGetValue(appId, out var cached)) return cached;
        return _appPublicIds[appId] = Block(_appRepo.GetPublicIdByIdAsync(appId));
    }

    private string? AppDateFormat(long appId)
    {
        if (_appDateFormats.TryGetValue(appId, out var cached)) return cached;
        return _appDateFormats[appId] = FormulaDateFormat.ForApp(Block(_appRepo.GetByIdAsync(appId))?.Formatting);
    }

    private TimeZoneInfo AppZone(long appId)
    {
        if (_appZones.TryGetValue(appId, out var cached)) return cached;
        return _appZones[appId] = AppTimeZone.ResolveOrUtc(Block(_appRepo.GetTimeZoneIdByIdAsync(appId)));
    }

    private static T Block<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private sealed class ProjectorRecordContext : IRecordContext
    {
        private readonly IRecordContext _inner;
        private readonly Dictionary<long, object?> _computed;

        public ProjectorRecordContext(IRecordContext inner, Dictionary<long, object?> computed)
        {
            _inner = inner;
            _computed = computed;
        }

        public object? GetValue(long fid)
        {
            if (_computed.TryGetValue(fid, out var v)) return v;
            return _inner.GetValue(fid);
        }
    }
}
