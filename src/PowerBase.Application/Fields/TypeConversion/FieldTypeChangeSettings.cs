using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>
/// The Settings JSON and Default value a field gets when it changes type (docs/field-type-conversion.md).
/// Settings start from the new type's defaults, except where something must carry over:
/// a formula's expression (Formula → Formula), the numeric family's display options, and SingleSelect choices.
/// A Lookup / Summary / Report Link leaves its relationship: none of its settings (relationship, source, function,
/// link target) carry over.
/// Pure — unit-tested without a database.
/// </summary>
public static class FieldTypeChangeSettings
{
    public static string? Build(AppField field, string targetTypeCode, ConversionKind kind, IReadOnlyList<string>? selectChoices = null,
        ReportLinkTargetDto? reportLinkTarget = null, Guid targetAppPublicId = default)
    {
        switch (kind)
        {
            case ConversionKind.ToReportLink:
                // Nothing carries over: the link is built from the request (no target yet, as in a preview: none).
                return reportLinkTarget is null ? null : ReportLinkSettingsJson(reportLinkTarget, targetAppPublicId, LinkTextOf(field));

            case ConversionKind.FormulaToFormula:
                // The expression is kept and recompiled as the new result type; display options reset.
                var expression = FormulaTypeMap.ExpressionAndType(field.TypeCode, field.Settings)?.Expression;
                if (string.IsNullOrWhiteSpace(expression)) return null;
                return new JsonObject { [targetTypeCode == "Formula_Url" ? "template" : "expression"] = expression }.ToJsonString();

            case ConversionKind.NumericFamily:
                // Same settings shape for the whole family. DisplayAs must name the new type, or the next ordinary
                // Save on the field page would switch the type straight back (UpdateFieldCommandHandler).
                return SetProperty(field.Settings, "displayAs", targetTypeCode);

            case ConversionKind.ReferenceUnlinkToFormula:
                // A calculated Reference keeps its formula, as Formula → Formula does; any other field starts empty.
                var referenceFormula = field.TypeCode == "Reference" ? FormulaTypeMap.ParseReferenceSettings(field.Settings)?.FormulaExpression : null;
                if (string.IsNullOrWhiteSpace(referenceFormula)) return null;
                return new JsonObject { [targetTypeCode == "Formula_Url" ? "template" : "expression"] = referenceFormula }.ToJsonString();

            case ConversionKind.ScalarToFormula or ConversionKind.ComputedToFormula:
                // Never restore an old expression: the field starts as an empty formula.
                return null;

            case ConversionKind.ComputedToScalar:
                // The target type's defaults only (plus select choices): no relationship keys carry over.
                return SelectOptions(targetTypeCode, selectChoices);

            default:
                return SelectOptions(targetTypeCode, selectChoices);
        }
    }

    /// <summary>The Report Link settings JSON for a chosen target, in the shape (camelCase ReportLinkSettings) the
    /// relationship-created Report Link stores. The target is always in the field's own app
    /// (<paramref name="targetAppPublicId"/>): the grid builds the link's URL from it. <paramref name="linkText"/> labels
    /// the link — without it the grid shows the matched value, which for Record ID# is a bare record id.</summary>
    internal static string ReportLinkSettingsJson(ReportLinkTargetDto target, Guid targetAppPublicId, string? linkText)
    {
        var obj = new JsonObject();
        if (targetAppPublicId != Guid.Empty) obj["targetAppPublicId"] = targetAppPublicId.ToString();
        if (target.TargetTablePublicId != Guid.Empty) obj["targetTablePublicId"] = target.TargetTablePublicId.ToString();
        if (target.TargetFid > 0) obj["targetFid"] = target.TargetFid;
        if (target.SourceFid is int sourceFid) obj["sourceFid"] = sourceFid;
        if (!string.IsNullOrWhiteSpace(linkText)) obj["linkText"] = linkText;
        return obj.ToJsonString();
    }

    /// <summary>The link text a field gets when it becomes a Report Link: its label (else its name).</summary>
    internal static string LinkTextOf(AppField field) => string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label!;

    private static string? SelectOptions(string targetTypeCode, IReadOnlyList<string>? selectChoices) =>
        targetTypeCode is "SingleSelect" or "MultiSelect"
            ? new JsonObject { ["options"] = new JsonArray((selectChoices ?? []).Select(c => (JsonNode)c!).ToArray()) }.ToJsonString()
            : null;

    /// <summary>The field's Default value converted to the new type, or null when it can't be carried over.
    /// Only text-like and numeric defaults carry over; every other type starts without a default. A Lookup / Summary /
    /// Report Link is computed, so it has no default of its own to carry over.</summary>
    public static string? BuildDefaultValue(AppField field, string targetTypeCode, FieldValueConversionContext context)
    {
        if (string.IsNullOrWhiteSpace(field.DefaultValue) || FieldTypeConversionMatrix.IsFormula(targetTypeCode)) return null;
        if (field.TypeCode is "Lookup" or "Summary" or "ReportLink") return null;
        if (targetTypeCode is not ("Text" or "TextMultiLine" or "RichText" or "SingleSelect" or "Email" or "Url"
            or "Number" or "Currency" or "Percent" or "Rating")) return null;

        var converted = FieldValueConverter.Convert(field.DefaultValue, field.TypeCode, targetTypeCode, context).Value;
        return converted switch
        {
            null => null,
            decimal d => d.ToString("0.##########", CultureInfo.InvariantCulture),
            _ => Convert.ToString(converted, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Sets one property on a settings object, matching an existing key case-insensitively and keeping
    /// every other property as stored.</summary>
    internal static string SetProperty(string? settingsJson, string name, string value)
    {
        JsonObject obj;
        try
        {
            obj = string.IsNullOrWhiteSpace(settingsJson) ? new JsonObject() : JsonNode.Parse(settingsJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            obj = new JsonObject();
        }

        var existing = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        obj[existing ?? name] = value;
        return obj.ToJsonString();
    }
}
