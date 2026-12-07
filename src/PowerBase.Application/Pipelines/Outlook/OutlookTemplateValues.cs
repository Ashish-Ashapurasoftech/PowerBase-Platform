using System.Globalization;
using System.Text.Json;

namespace PowerBase.Application.Pipelines.Outlook;

/// <summary>
/// Quickbase renders the Outlook channel's values with Jinja (Python): an email address object prints "None", a list of
/// recipients or attachments prints "no-id" per item (", " between them), booleans print "True"/"False". Step outputs are
/// JSON, so before a template renders, the outputs of Outlook steps (and loop items over them) are turned into these
/// value types; everything else renders exactly as before.
/// </summary>
public static class OutlookTemplateValues
{
    public sealed class QbObject : Dictionary<string, object?>
    {
        public QbObject() : base(StringComparer.Ordinal) { }
    }

    public sealed class QbList : List<object?> { }

    public sealed record QbBool(bool Value)
    {
        public override string ToString() => Value ? "True" : "False";
    }

    /// <summary>Text for a value of these types; null for any other value (the template engine's own rules apply).</summary>
    public static string? ToText(object? value) => value switch
    {
        QbObject => "None",
        QbBool flag => flag.ToString(),
        QbList list => string.Join(", ", list.Select(item => item switch
        {
            null => "None",
            QbObject => "no-id",
            QbList => "no-id",
            _ => ToText(item) ?? Convert.ToString(item, CultureInfo.InvariantCulture) ?? ""
        })),
        _ => null
    };

    /// <summary>How an Outlook date-time prints in a template: the app's date settings (format, separator, time zone).</summary>
    public delegate string DatePrinter(DateTimeOffset value);

    public static object? Wrap(JsonElement element) => Wrap(element, null);

    public static object? Wrap(JsonElement element, DatePrinter? printDate) => element.ValueKind switch
    {
        JsonValueKind.Object => WrapObject(element, printDate),
        JsonValueKind.Array => WrapList(element, printDate),
        JsonValueKind.String => PrintString(element.GetString()!, printDate),
        JsonValueKind.Number => element.TryGetInt64(out var whole) ? whole : element.GetDouble(),
        JsonValueKind.True => new QbBool(true),
        JsonValueKind.False => new QbBool(false),
        _ => null
    };

    /// <summary>A stored Outlook date ("2026-12-02T07:16:30+00:00") prints by the app's date settings; any other text as it is.</summary>
    private static string PrintString(string text, DatePrinter? printDate)
    {
        if (printDate == null || OutlookEmailMapper.PrintedDateTime(text) == text) return OutlookEmailMapper.PrintedDateTime(text);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? printDate(value) : text;
    }

    private static QbObject WrapObject(JsonElement element, DatePrinter? printDate)
    {
        var result = new QbObject();
        foreach (var property in element.EnumerateObject()) result[property.Name] = Wrap(property.Value, printDate);
        return result;
    }

    private static QbList WrapList(JsonElement element, DatePrinter? printDate)
    {
        var result = new QbList();
        foreach (var item in element.EnumerateArray()) result.Add(Wrap(item, printDate));
        return result;
    }

    /// <summary>Replaces the template inputs of Outlook steps (and of loops over Outlook searches) by Quickbase-rendering values.</summary>
    public static void WrapOutlookOutputs(Dictionary<string, object> steps, IReadOnlyList<Domain.Entities.PipelineStep> allSteps, DatePrinter? printDate = null)
    {
        foreach (var step in allSteps)
        {
            var outlook = OutlookStepTypes.IsOutlookStep(step.Subtype) || step.Subtype == OutlookStepTypes.NEW_EMAIL || OutlookCalendarStepTypes.IsTrigger(step.Subtype);
            if (outlook)
            {
                if (steps.TryGetValue(step.RefId, out var output) && output is JsonElement json) steps[step.RefId] = Wrap(json, printDate)!;
                if (step.Type == "trigger" && steps.TryGetValue("trigger", out var trigger) && trigger is JsonElement triggerJson)
                    steps["trigger"] = Wrap(triggerJson, printDate)!;
                continue;
            }
            if (step.Type != "loop" || !steps.TryGetValue(step.RefId, out var scope) || scope is not JsonElement { ValueKind: JsonValueKind.Object } scopeJson)
                continue;
            var source = LoopSource(step.ConfigJson);
            var target = allSteps.FirstOrDefault(s => s.RefId == source || s.Id.ToString() == source);
            if (target == null || !OutlookStepTypes.IsSearch(target.Subtype)) continue;
            var wrapped = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in scopeJson.EnumerateObject())
                wrapped[property.Name] = property.Name == "item" ? Wrap(property.Value, printDate) : PlainValue(property.Value);
            steps[step.RefId] = wrapped;
        }
    }

    private static object? PlainValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var whole) ? whole : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element
    };

    private static string? LoopSource(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.TryGetProperty("loopOverStepId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
