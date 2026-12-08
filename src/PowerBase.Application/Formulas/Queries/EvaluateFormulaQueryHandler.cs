using System.Globalization;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Formula;
using PowerBase.Formula.Diagnostics;
using PowerBase.Formula.Evaluation;
using PowerBase.Formula.Types;

namespace PowerBase.Application.Formulas.Queries;

public sealed record EvaluateFormulaQuery(
    Guid TablePublicId,
    string Expression,
    string? ExpectedType,
    IReadOnlyDictionary<long, object?> Values);

public sealed class EvaluateFormulaResult
{
    public bool Valid { get; init; }
    public string ResultType { get; init; } = string.Empty;
    public object? Value { get; init; }
    public IReadOnlyList<FormulaDiagnosticDto> Diagnostics { get; init; } = [];
}

/// <summary>One expression of a batch, answered under <see cref="Key"/> (the caller's own id for it: a field id, a rule id ...).</summary>
public sealed record EvaluateFormulaBatchItem(string Key, string Expression, string? ExpectedType);

/// <summary>Several expressions evaluated against ONE set of field values (the form's current state) in one request.</summary>
public sealed record EvaluateFormulaBatchQuery(
    Guid TablePublicId,
    IReadOnlyDictionary<long, object?> Values,
    IReadOnlyList<EvaluateFormulaBatchItem> Items);

/// <summary>
/// What <see cref="EvaluateFormulaResult"/> is for one expression, plus the caller's key. <see cref="Failed"/> is set when the
/// expression could not be answered at all (an unexpected error while evaluating it): the single-expression call answers that with
/// an HTTP error, and callers treat it as "no value" - so a failed item is never a real answer and must not be remembered.
/// </summary>
public sealed class EvaluateFormulaBatchItemResult
{
    public string Key { get; init; } = string.Empty;
    public bool Valid { get; init; }
    public string ResultType { get; init; } = string.Empty;
    public object? Value { get; init; }
    public IReadOnlyList<FormulaDiagnosticDto> Diagnostics { get; init; } = [];
    public bool Failed { get; init; }
}

public sealed class EvaluateFormulaBatchResult
{
    /// <summary>One result per requested item, in the order they were asked.</summary>
    public IReadOnlyList<EvaluateFormulaBatchItemResult> Results { get; init; } = [];
}

/// <summary>
/// Compiles and evaluates an expression against supplied field values — drives the
/// live preview in the formula editor and form-rule builder. Runtime errors fail
/// soft to a null value (the formula still "validates").
/// </summary>
public sealed class EvaluateFormulaQueryHandler
{
    /// <summary>The most expressions one batch may carry (a form with more formula fields and rules than this is asked in several batches).</summary>
    public const int MaxBatchItems = 500;

    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly FormulaEngine _engine;
    private readonly IQueryContext _queryContext;
    private readonly IFormulaRuntimeContext _runtime;
    private readonly IRecordRepository _recordRepo;
    private readonly IAppRepository _appRepo;
    private readonly IUserRepository _userRepo;
    private readonly IAppVariableRepository? _variableRepo;

    public EvaluateFormulaQueryHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        FormulaEngine engine,
        IQueryContext queryContext,
        IFormulaRuntimeContext runtime,
        IRecordRepository recordRepo,
        IAppRepository appRepo,
        IUserRepository userRepo,
        IAppVariableRepository? variableRepo = null)
    {
        _variableRepo = variableRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _engine = engine;
        _queryContext = queryContext;
        _runtime = runtime;
        _recordRepo = recordRepo;
        _appRepo = appRepo;
        _userRepo = userRepo;
    }

    public async Task<EvaluateFormulaResult> HandleAsync(EvaluateFormulaQuery query, CancellationToken ct = default)
    {
        var table = await LoadAsync(query.TablePublicId, ct);
        return await EvaluateAsync(table, query.Expression, query.ExpectedType, new ValuesRecordContext(query.Values), ct);
    }

    /// <summary>
    /// Evaluates every expression of <paramref name="query"/> against the one set of values, answering each exactly as
    /// <see cref="HandleAsync"/> would for it alone (it IS that code, run per expression). What a batch saves is the per-request
    /// work around it: the table, its fields, the table aliases and the app variables are read once, not once per expression,
    /// and an expression that appears more than once is evaluated once.
    /// </summary>
    public async Task<EvaluateFormulaBatchResult> HandleBatchAsync(EvaluateFormulaBatchQuery query, CancellationToken ct = default)
    {
        if (query.Items.Count > MaxBatchItems)
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["Items"] = [$"A batch can evaluate at most {MaxBatchItems} expressions; this one has {query.Items.Count}."],
            });
        if (query.Items.Count == 0) return new EvaluateFormulaBatchResult();

        var table = await LoadAsync(query.TablePublicId, ct);
        var values = new ValuesRecordContext(query.Values);

        // Items are evaluated one after another: the user directory the evaluator reads through is not safe to share across threads.
        var answers = new Dictionary<(string Expression, string? ExpectedType), EvaluateFormulaResult?>();
        var results = new List<EvaluateFormulaBatchItemResult>(query.Items.Count);
        foreach (var item in query.Items)
        {
            ct.ThrowIfCancellationRequested();
            var key = (item.Expression ?? string.Empty, item.ExpectedType);
            if (!answers.TryGetValue(key, out var answer))
            {
                // The single call turns an unexpected error into an HTTP error for that expression only; here it must not sink the others.
                try { answer = await EvaluateAsync(table, key.Item1, key.ExpectedType, values, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { answer = null; }
                answers[key] = answer;
            }

            results.Add(answer is null
                ? new EvaluateFormulaBatchItemResult { Key = item.Key, Failed = true }
                : new EvaluateFormulaBatchItemResult
                {
                    Key = item.Key,
                    Valid = answer.Valid,
                    ResultType = answer.ResultType,
                    Value = answer.Value,
                    Diagnostics = answer.Diagnostics,
                });
        }
        return new EvaluateFormulaBatchResult { Results = results };
    }

    /// <summary>Everything about the table that does not depend on the expression or the values: read once per request.</summary>
    private sealed class TableToEvaluate
    {
        public required AppTable Table { get; init; }
        public required IReadOnlyList<AppField> Fields { get; init; }
        public required AppFieldSchema Schema { get; init; }
        public required AppTableAliasSchema Aliases { get; init; }
        public required AppVariableSchema Variables { get; init; }

        /// <summary>Resolves user ids for the whole request (it caches what it reads); evaluation is sequential, so one is shared.</summary>
        public required FormulaUserDirectory Users { get; init; }

        private IReadOnlyDictionary<long, string>? _kinds;
        private IReadOnlyDictionary<long, FormulaType>? _fieldTypes;
        private Task<Guid>? _appPublicId;
        private Task<string?>? _appTimeZoneId;
        private Task<string?>? _appDateFormat;

        public IReadOnlyDictionary<long, string> Kinds => _kinds ??= StructuredValueContext.KindsOf(Fields);
        public IReadOnlyDictionary<long, FormulaType> FieldTypes => _fieldTypes ??= FormulaTypeMap.FieldTypesByFid(Fields);

        /// <summary>Looked up when the first expression that compiles needs it, so a request whose expressions all fail to compile never asks.</summary>
        public Task<Guid> AppPublicIdAsync(IAppRepository appRepo, CancellationToken ct) => _appPublicId ??= appRepo.GetPublicIdByIdAsync(Table.AppId, ct);

        /// <summary>The app's time zone, which the preview evaluates in so it shows what the saved formula will give.</summary>
        public async Task<TimeZoneInfo> TimeZoneAsync(IAppRepository appRepo, CancellationToken ct) =>
            PowerBase.Domain.ValueObjects.AppTimeZone.ResolveOrUtc(await (_appTimeZoneId ??= appRepo.GetTimeZoneIdByIdAsync(Table.AppId, ct)));

        /// <summary>The app's formula date format (its Formatting settings), so ToText and '&' write dates as the saved formula will.</summary>
        public Task<string?> DateFormatAsync(IAppRepository appRepo, CancellationToken ct) =>
            _appDateFormat ??= LoadDateFormatAsync(appRepo, ct);

        private async Task<string?> LoadDateFormatAsync(IAppRepository appRepo, CancellationToken ct) =>
            FormulaDateFormat.ForApp((await appRepo.GetByIdAsync(Table.AppId, ct))?.Formatting);
    }

    private async Task<TableToEvaluate> LoadAsync(Guid tablePublicId, CancellationToken ct)
    {
        var table = await _tableRepo.GetByPublicIdAsync(tablePublicId, ct);
        var fields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        var schema = new AppFieldSchema(fields);

        var aliasSchema = await AppTableAliasSchema.BuildAsync(_tableRepo, table.AppId, ct);
        var variableSchema = new AppVariableSchema(await FormulaVariables.LoadAsync(_variableRepo, table.AppId, ct));
        return new TableToEvaluate
        {
            Table = table,
            Fields = fields,
            Schema = schema,
            Aliases = aliasSchema,
            Variables = variableSchema,
            Users = new FormulaUserDirectory(_userRepo),
        };
    }

    private async Task<EvaluateFormulaResult> EvaluateAsync(
        TableToEvaluate t, string? expression, string? expectedType, ValuesRecordContext values, CancellationToken ct)
    {
        var compiled = _engine.Compile(expression ?? string.Empty, t.Schema, FormulaTypeMap.ParseExpected(expectedType), t.Aliases, t.Variables);
        var diagnostics = compiled.Diagnostics.Select(FormulaDiagnosticDto.From).ToList();

        if (compiled.HasErrors)
            return new EvaluateFormulaResult { Valid = false, ResultType = FormulaTypeMap.ResultTypeName(compiled), Value = null, Diagnostics = diagnostics };

        // A fresh cross-table context per expression: each expression keeps its own query budget and answers, as when asked alone.
        var crossTable = new CrossTableQueryContext(_tableRepo, _fieldRepo, _recordRepo, t.Table);
        var context = new CrossTableRecordContext(new StructuredValueContext(values, t.Kinds), crossTable);
        var appPublicId = await t.AppPublicIdAsync(_appRepo, ct);
        var options = new EvaluationOptions
        {
            UtcNow = DateTime.UtcNow,
            TimeZone = await t.TimeZoneAsync(_appRepo, ct),
            UserLookup = t.Users.Lookup,
            FieldTypes = t.FieldTypes,
            CurrentUser = _queryContext.UserId > 0
                ? new UserRef(_queryContext.UserId.ToString(CultureInfo.InvariantCulture), _queryContext.UserEmail, _queryContext.UserName)
                : null,
            AppId = appPublicId.ToString(),
            // Dates written as text (ToText, '&') follow the app's date format, as in Quickbase.
            DateFormat = await t.DateFormatAsync(_appRepo, ct),
            TableId = t.Table.PublicId.ToString(),
            UrlRoot = _runtime.UrlRoot,
            ReturnUrl = _runtime.ReturnUrl,
        };

        object? value;
        try { value = FormulaRawValue.ToRaw(_engine.Evaluate(compiled, context, options)); }
        catch (FormulaEvaluationException ex)
        {
            value = null;
            // A formula that reads a field chosen per record is type-checked as it runs, so this is where its
            // type errors ("Formula returns Date but Number is required") surface. Other formulas fail soft as before.
            if (compiled.UsesDynamicFieldReference)
            {
                diagnostics.Add(FormulaDiagnosticDto.From(new FormulaDiagnostic(
                    FormulaErrorCode.TypeMismatch, ex.Message, TextSpan.FromBounds(0, (expression ?? string.Empty).Length))));
                return new EvaluateFormulaResult { Valid = false, ResultType = FormulaTypeMap.ResultTypeName(compiled), Value = null, Diagnostics = diagnostics };
            }
        }

        // A User / User List result evaluates to bare user ids — show names in the live preview,
        // the same as a saved Formula_User / Formula_ListUser record read does.
        if (compiled.ResultType is FormulaType.User or FormulaType.UserList)
            value = await ResolveUserNamesAsync(value, ct);

        return new EvaluateFormulaResult { Valid = true, ResultType = FormulaTypeMap.ResultTypeName(compiled), Value = value, Diagnostics = diagnostics };
    }

    /// <summary>Replaces numeric user ids in a User/User List value with display names. Ids that
    /// aren't numeric (e.g. a picker's userPublicId Guid) or have no known name are left as-is.</summary>
    private async Task<object?> ResolveUserNamesAsync(object? value, CancellationToken ct)
    {
        var raw = value switch
        {
            string s => new[] { s },
            IEnumerable<string> list => list.ToArray(),
            _ => null,
        };
        if (raw is null) return value;

        var ids = raw.Select(r => long.TryParse(r, out var id) ? id : (long?)null)
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        if (ids.Count == 0) return value;

        var names = await _userRepo.GetNamesByIdsAsync(ids, ct);
        string Resolve(string r) => long.TryParse(r, out var id) && names.TryGetValue(id, out var n) ? n : r;

        return value is string single ? Resolve(single) : raw.Select(Resolve).ToList();
    }
}
