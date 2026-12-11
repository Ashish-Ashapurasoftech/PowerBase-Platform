using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Pipelines;

/// <summary>
/// What a Create Record step's output field reads as in text. Quickbase's step returns the value it was GIVEN, converted to the
/// field's type, not the value read back from the record (live probes, Test app, 2026-12-10): a number " 42 " reads "42",
/// "1e3" reads "1E+3", "12." reads "12" (a Python Decimal); a time of day "15:45" stays "15:45"; a duration "1.5" reads "1".
/// A value copied from a trigger keeps the trigger's text ("4.0" stays "4.0"). The step keeps these under <see cref="OutputKey"/>.
/// </summary>
public static class QuickbaseMappedText
{
    /// <summary>The step-output key holding the as-given text of each mapped field (fid_N → text).</summary>
    public const string OutputKey = "_as_mapped";

    private static readonly HashSet<string> NumberTypes = new(StringComparer.OrdinalIgnoreCase)
        { "Number", "Numeric", "Currency", "Percent", "Rating", "Float", "Integer" };

    /// <summary>The text Quickbase's output gives for <paramref name="mapped"/> written into <paramref name="field"/>; null = read the record as before.</summary>
    public static string? For(AppField field, string mapped)
    {
        var type = field.TypeCode ?? "";
        var text = mapped.Trim();
        if (text.Length == 0) return null;
        if (NumberTypes.Contains(type)) return DecimalText(text);
        if (string.Equals(type, "Time", StringComparison.OrdinalIgnoreCase)) return text;
        if (string.Equals(type, "MultiSelect", StringComparison.OrdinalIgnoreCase)) return PythonList(MultiChoiceItems(text));
        if (string.Equals(type, "Duration", StringComparison.OrdinalIgnoreCase))
            return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? decimal.Truncate(d).ToString("0", CultureInfo.InvariantCulture) : null;
        return null;
    }

    /// <summary>The choices Quickbase's step reads from a mapped multi-choice text: split at "," and trimmed ("Red, Blue" → Red, Blue); a ";"
    /// does not split ("Red;Blue" is one item, which Quickbase still stores as two choices). A record's value (stored as a JSON array here) reaches
    /// Quickbase's step as "Red;Blue", so it is one item too (live run, Test app, 2026-12-11).</summary>
    internal static List<string> MultiChoiceItems(string text)
    {
        if (text.StartsWith('[') && text.EndsWith(']'))
            return [PipelineChoiceValues.ToQuickbaseText(text)];
        return text.Split(',').Select(i => i.Trim()).Where(i => i.Length > 0).ToList();
    }

    /// <summary>A list of text as Python prints it: ['Red', 'Blue'].</summary>
    internal static string PythonList(IEnumerable<string> items) => "[" + string.Join(", ", items.Select(PythonString)) + "]";

    private static string PythonString(string s)
    {
        var quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var body = s.Replace("\\", "\\\\");
        if (quote == '\'') body = body.Replace("'", "\\'");
        return quote + body + quote;
    }

    private static readonly Regex DecimalLiteral = new(@"^(?<sign>[+-])?(?<int>\d*)(?:\.(?<frac>\d*))?(?:[eE](?<exp>[+-]?\d+))?$", RegexOptions.Compiled);

    /// <summary>The text of a Python <c>Decimal</c> made from <paramref name="text"/> (its <c>__str__</c>); null when it is not a number.</summary>
    public static string? DecimalText(string text)
    {
        var m = DecimalLiteral.Match(text.Trim());
        if (!m.Success || m.Groups["int"].Length + m.Groups["frac"].Length == 0) return null;
        var frac = m.Groups["frac"].Value;
        var digits = (m.Groups["int"].Value + frac).TrimStart('0');
        if (digits.Length == 0) digits = "0";
        if (!int.TryParse(m.Groups["exp"].Success ? m.Groups["exp"].Value : "0", NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var e))
            return null;
        var exp = e - frac.Length;
        var leftDigits = exp + digits.Length;
        var dotPlace = exp <= 0 && leftDigits > -6 ? leftDigits : 1;
        string intPart, fracPart;
        if (dotPlace <= 0) { intPart = "0"; fracPart = "." + new string('0', -dotPlace) + digits; }
        else if (dotPlace >= digits.Length) { intPart = digits + new string('0', dotPlace - digits.Length); fracPart = ""; }
        else { intPart = digits[..dotPlace]; fracPart = "." + digits[dotPlace..]; }
        var expPart = leftDigits == dotPlace ? "" : "E" + (leftDigits - dotPlace).ToString("+0;-0", CultureInfo.InvariantCulture);
        var sign = m.Groups["sign"].Value == "-" ? "-" : "";
        return sign + intPart + fracPart + expPart;
    }

    private static readonly Regex StepFieldToken = new(@"^\{\{\s*(?:steps\.)?(?<ref>[A-Za-z][A-Za-z0-9_]*)\.(?<fid>fid_\d+)\s*\}\}$", RegexOptions.Compiled);

    /// <summary>Whether a <c>{{step.fid_N}}</c> token reads the output of a Create / Update Record step (which keeps <see cref="OutputKey"/>).</summary>
    public static bool IsRecordActionOutput(string token, string payloadJson) => Kept(token, payloadJson, out _, out _);

    /// <summary>The as-given text a <c>{{step.fid_N}}</c> token reads, when that step kept one; null otherwise.</summary>
    public static string? Lookup(string token, string payloadJson)
        => Kept(token, payloadJson, out var kept, out var fid) && kept.TryGetValue(fid, out var text) ? text : null;

    private static bool Kept(string token, string payloadJson, out Dictionary<string, string> kept, out string fid)
    {
        kept = new Dictionary<string, string>();
        fid = "";
        var m = StepFieldToken.Match(token);
        if (!m.Success || string.IsNullOrEmpty(payloadJson) || !payloadJson.Contains(OutputKey, StringComparison.Ordinal)) return false;
        fid = m.Groups["fid"].Value;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (!doc.RootElement.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Object) return false;
            var reference = m.Groups["ref"].Value;
            if (!steps.TryGetProperty(reference, out var output) && !steps.TryGetProperty("ref_" + reference, out output)) return false;
            if (output.ValueKind != JsonValueKind.Object || !output.TryGetProperty(OutputKey, out var map) || map.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in map.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) kept[p.Name] = p.Value.GetString()!;
            return true;
        }
        catch (JsonException) { return false; }
    }
}
