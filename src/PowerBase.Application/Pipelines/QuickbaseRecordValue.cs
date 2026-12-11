using System.Globalization;
using System.Text.RegularExpressions;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Pipelines;

/// <summary>
/// How Create Record / Update Record read a mapped value for a number or checkbox field, as Quickbase does:
/// a number is read as written ("1234.5", "-3", "1e3"), so "1,234.50" or "$1,234.50" fails the step with
/// "Validation error: in field **amount**: not a valid number"; a checkbox reads true / yes / y / 1 as checked and
/// any other text ("maybe") as unchecked rather than failing. Other types are left to the step's own parsing.
/// </summary>
public static class QuickbaseRecordValue
{
    private static readonly HashSet<string> NumberTypes = new(StringComparer.OrdinalIgnoreCase)
        { "Numeric", "Currency", "Percent", "Integer", "Float", "Number", "Rating", "Duration" };
    private static readonly HashSet<string> CheckboxTypes = new(StringComparer.OrdinalIgnoreCase) { "Checkbox", "Boolean", "Bool" };
    private static readonly HashSet<string> DateTypes = new(StringComparer.OrdinalIgnoreCase) { "Date", "Date_Time", "DateTime", "Timestamp" };

    public static bool IsDateType(string? typeCode) => typeCode != null && DateTypes.Contains(typeCode);

    /// <summary>The field's key in Quickbase's messages: its name in snake case ("Start Date" becomes "start_date").</summary>
    public static string Key(string label) =>
        Regex.Replace(label.Trim().ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');

    public static string InvalidDate(string label, string value) =>
        $"Validation error: in field **{Key(label)}**: Validation error: Invalid date/time value: {value.Trim()}";

    public static (bool Handled, object? Value) Read(string value, AppField field, string label)
    {
        var type = field.TypeCode ?? "";
        if (string.IsNullOrWhiteSpace(value) || !(NumberTypes.Contains(type) || CheckboxTypes.Contains(type)))
            return (false, null);
        var text = value.Trim();
        if (CheckboxTypes.Contains(type))
            return (true, text.ToLowerInvariant() is "y" || (PipelineChoiceValues.TryParseCheckbox(text, out var on) && on));
        if (string.Equals(type, "Duration", StringComparison.OrdinalIgnoreCase))
        {
            // Quickbase reads a duration as whole milliseconds: "90" is 90 msecs, "1.5" is 1 msec; "1:30" or "2 hours" fail the step
            // (live Create Record probes, Test app, 2026-12-10). A PowerBase duration is stored in minutes.
            if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
                return (true, decimal.Truncate(ms) / 60000m);
            var key = Key(label);
            var coerce = $"Validation error: in field **{key}**: field '{key}' could not be coerced; must be of integer type";
            throw new PipelineMappingException(coerce, new FormatException(coerce));
        }
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            // A rating is one of its star choices, 0 to the field's maximum: Quickbase refuses 3.5 or 6 on a 5-star
            // field (live Create Record run, Test app, 2026-12-10).
            if (string.Equals(type, "Rating", StringComparison.OrdinalIgnoreCase) && (number != decimal.Truncate(number) || number < 0 || number > RatingMax(field)))
            {
                var fidText = field.Fid is int fid ? $" with field id {fid}" : "";
                var invalid = $"Quickbase reported an error: Invalid input; You must provide a valid choice for the field named \"{label}\"{fidText}.; Error Code: 2; Transaction ID: {Guid.NewGuid()}";
                throw new PipelineMappingException(invalid, new FormatException(invalid));
            }
            return (true, number);
        }
        var message = $"Validation error: in field **{Key(label)}**: not a valid number";
        throw new PipelineMappingException(message, new FormatException(message));
    }

    /// <summary>A Rating field's star count (its "max" setting, 1–20), else 5 — as the record grid reads it.</summary>
    internal static int RatingMax(AppField field)
    {
        if (string.IsNullOrWhiteSpace(field.Settings)) return 5;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(field.Settings);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("max", out var max) && max.TryGetInt32(out var n) && n is >= 1 and <= 20 ? n : 5;
        }
        catch (System.Text.Json.JsonException) { return 5; }
    }

    private static readonly Regex UniqueMessage = new("^'(?<label>.+)' must be unique \u2014 this value is already in use[.]$");

    /// <summary>A record that breaks a Unique field, worded as Quickbase reports it ("…The field named "Key" with field id 12
    /// requires a unique value.; Error Code: 51; Transaction ID: …", a new id for each error, as Quickbase gives one); null when the error is not that.</summary>
    public static ValidationException? AsQuickbaseUnique(ValidationException error, IEnumerable<AppField> fields)
    {
        var messages = error.Errors.Values.SelectMany(m => m).ToList();
        if (messages.Count == 0) messages.Add(error.Message);
        var match = messages.Select(m => UniqueMessage.Match(m)).FirstOrDefault(m => m.Success);
        if (match is null) return null;
        var label = match.Groups["label"].Value;
        var field = fields.FirstOrDefault(f => string.Equals(f.Label ?? f.Name, label, StringComparison.Ordinal))
            ?? fields.FirstOrDefault(f => string.Equals(f.Name, label, StringComparison.Ordinal));
        var fid = field?.Fid is int n ? $" with field id {n}" : "";
        var text = "Quickbase reported an error: Trying to add a non-unique value to a field marked unique; " +
            $"The field named \"{label}\"{fid} requires a unique value.; Error Code: 51; Transaction ID: {Guid.NewGuid()}";
        return new ValidationException(new Dictionary<string, string[]> { ["Unique"] = [text] });
    }
}
