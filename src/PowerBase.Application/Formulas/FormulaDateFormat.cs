using PowerBase.Application.Common.Formatting;

namespace PowerBase.Application.Formulas;

/// <summary>The app's date format as the formula engine's <c>EvaluationOptions.DateFormat</c>: Quickbase writes a date
/// as text in the app's format ("11-11-2026" in an MM-DD-YYYY app), so ToText and '&amp;' must too.
/// Used where formulas run on records; pipelines and data imports keep yyyy-MM-dd.</summary>
public static class FormulaDateFormat
{
    /// <summary>A .NET custom date format (<c>MM'-'dd'-'yyyy</c>) from an app's raw <c>Formatting</c> JSON.
    /// Unset or unreadable formatting gives the app default, MM-DD-YYYY.</summary>
    public static string ForApp(string? formattingJson)
    {
        var date = DisplayValueFormatter.ParseAppFormatting(formattingJson).Date;
        var format = string.IsNullOrWhiteSpace(date.FormatString) ? "MM-DD-YYYY" : date.FormatString;
        var separator = date.Separator == "/" ? "/" : "-";
        var tokens = format.Split('-', '/', '.')
            .Select(t => t.Trim().ToUpperInvariant() switch
            {
                "YYYY" => "yyyy",
                "YY" => "yy",
                "DD" => "dd",
                "MM" => "MM",
                _ => null,
            })
            .ToList();
        if (tokens.Count != 3 || tokens.Any(t => t is null)) tokens = ["MM", "dd", "yyyy"];
        return string.Join($"'{separator}'", tokens);
    }
}
