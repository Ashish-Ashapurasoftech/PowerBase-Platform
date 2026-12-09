using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Attributes;
using PowerBase.API.Models;
using PowerBase.API.Models.Formulas;
using PowerBase.Application.Formulas.Queries;
using PowerBase.Domain.Constants;

namespace PowerBase.API.Controllers;

[ApiController]
public class FormulaController : ControllerBase
{
    private readonly ValidateFormulaQueryHandler _validateHandler;
    private readonly EvaluateFormulaQueryHandler _evaluateHandler;

    public FormulaController(
        ValidateFormulaQueryHandler validateHandler,
        EvaluateFormulaQueryHandler evaluateHandler)
    {
        _validateHandler = validateHandler;
        _evaluateHandler = evaluateHandler;
    }

    /// <summary>Compile a formula against a table's fields and return diagnostics (drives inline authoring errors).</summary>
    [HttpPost("tables/{tableId:guid}/formula/validate")]
    [RequireAppPermission(PermissionCodes.FieldsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<ValidateFormulaResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Validate(Guid tableId, [FromBody] ValidateFormulaRequest request, CancellationToken ct)
    {
        var result = await _validateHandler.HandleAsync(
            new ValidateFormulaQuery(
                tableId, request.Expression, request.ExpectedType,
                request.SummaryVariables?.Select(v => new PowerBase.Application.Reports.SummaryVariable { FieldId = v.FieldId, Function = v.Function, Name = v.Name }).ToList()), ct);
        return Ok(new ApiResponse<ValidateFormulaResult>(result));
    }

    /// <summary>Compile and evaluate a formula against supplied field values (drives live preview).</summary>
    [HttpPost("tables/{tableId:guid}/formula/evaluate")]
    [RequireAppPermission(PermissionCodes.RecordsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<EvaluateFormulaResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Evaluate(Guid tableId, [FromBody] EvaluateFormulaRequest request, CancellationToken ct)
    {
        var result = await _evaluateHandler.HandleAsync(
            new EvaluateFormulaQuery(tableId, request.Expression, request.ExpectedType, ToValues(request.Values)), ct);
        return Ok(new ApiResponse<EvaluateFormulaResult>(result));
    }

    /// <summary>
    /// Evaluate several formulas against ONE set of field values in one request — what the add/edit form needs after every edit
    /// (each formula field and each rule condition), instead of one request per formula that each re-sends the whole record.
    /// Each item is answered exactly as <c>evaluate</c> would answer it alone; an item that could not be answered at all comes
    /// back with <c>failed: true</c> rather than failing the others.
    /// </summary>
    [HttpPost("tables/{tableId:guid}/formula/evaluate-batch")]
    [RequireAppPermission(PermissionCodes.RecordsRead, AppAccessResolver.ByTableId)]
    [ProducesResponseType(typeof(ApiResponse<EvaluateFormulaBatchResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EvaluateBatch(Guid tableId, [FromBody] EvaluateFormulaBatchRequest request, CancellationToken ct)
    {
        var items = (request.Items ?? [])
            .Select(i => new EvaluateFormulaBatchItem(i.Key ?? string.Empty, i.Expression ?? string.Empty, i.ExpectedType))
            .ToList();
        var result = await _evaluateHandler.HandleBatchAsync(
            new EvaluateFormulaBatchQuery(tableId, ToValues(request.Values), items), ct);
        return Ok(new ApiResponse<EvaluateFormulaBatchResult>(result));
    }

    // Field-id keyed JSON values -> the CLR primitives the engine understands; keys that are not field ids are ignored.
    private static Dictionary<long, object?> ToValues(Dictionary<string, JsonElement>? raw)
    {
        var values = new Dictionary<long, object?>();
        if (raw is not null)
        {
            foreach (var (key, element) in raw)
                if (long.TryParse(key, out var fid))
                    values[fid] = Unwrap(element);
        }
        return values;
    }

    // Unwrap a JSON value into the CLR primitive the engine's value coercion understands.
    private static object? Unwrap(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetDecimal(out var d) ? d : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => element.ToString(),
    };
}
