using System.Text.RegularExpressions;

namespace PowerBase.API.QuickbaseApi.Common;

/// <summary>
/// Quickbase answers a body that is not JSON with its JavaScript parser's message, e.g.
/// "Expected double-quoted property name in JSON at position 9 (line 1 column 10)". This turns a System.Text.Json error into that form.
/// </summary>
public static class QbJsonErrors
{
    private static readonly Regex WHERE = new(@"LineNumber: (\d+) \| BytePositionInLine: (\d+)", RegexOptions.Compiled);

    private static readonly Regex CONVERT = new(@"converted to (?<type>[^.\s]+(?:\.[^.\s]+)*?)(?:\. |\.$)Path: \$(?<path>[^ |]*)", RegexOptions.Compiled);

    /// <summary>
    /// A JSON value of the wrong type, worded as Quickbase's schema check words it: "'options.top' must be integer",
    /// "'select' must be array"; the whole body not being an object is "must be object".
    /// </summary>
    public static string TypeError(string systemTextJsonMessage)
    {
        var m = CONVERT.Match(systemTextJsonMessage);
        if (!m.Success || m.Groups["path"].Value.Length == 0) return "must be object";
        var path = m.Groups["path"].Value.TrimStart('.');
        var type = m.Groups["type"].Value;
        var name = type.Contains("Int32") || type.Contains("Int64") ? "integer"
            : type.Contains("Boolean") ? "boolean"
            : type.Contains("List") || type.Contains("[]") || type.Contains("IEnumerable") ? "array"
            : type.Contains("String") ? "string"
            : type.Contains("Decimal") || type.Contains("Double") ? "number" : "object";
        return $"'{path}' must be {name}";
    }

    public static string Describe(string systemTextJsonMessage)
    {
        var m = WHERE.Match(systemTextJsonMessage);
        var line = m.Success ? int.Parse(m.Groups[1].Value) : 0;
        var col = m.Success ? int.Parse(m.Groups[2].Value) : 0;
        var where = line == 0 ? $"at position {col} (line 1 column {col + 1})" : $"at position {col} (line {line + 1} column {col + 1})";
        // Right after the opening "{" JavaScript says "Expected property name or '}'".
        if (line == 0 && col == 1 && systemTextJsonMessage.Contains("property name", StringComparison.OrdinalIgnoreCase))
            return $"Expected property name or '}}' in JSON {where}";
        if (systemTextJsonMessage.Contains("property name", StringComparison.OrdinalIgnoreCase)
            || systemTextJsonMessage.Contains("'}' is invalid", StringComparison.Ordinal))
            return $"Expected double-quoted property name in JSON {where}";
        if (systemTextJsonMessage.Contains("end of data", StringComparison.OrdinalIgnoreCase)
            || systemTextJsonMessage.Contains("Expected depth to be zero", StringComparison.OrdinalIgnoreCase))
            return $"Unexpected end of JSON input";
        return $"Unexpected token in JSON {where}";
    }
}
