namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>
/// Decides whether a relationship's Reference field may take a given type without breaking its link to the parent:
/// the new type must hold the parent key's value. Pure — no repositories.
/// </summary>
public static class ReferenceTypeFit
{
    private static readonly IReadOnlySet<string> NumberFit = new HashSet<string>(StringComparer.Ordinal)
        { "Number", "Currency", "Percent", "Rating", "Formula_Number" };

    private static readonly IReadOnlySet<string> DateFit = new HashSet<string>(StringComparer.Ordinal)
        { "Date", "DateTime", "Formula_Date", "Formula_DateTime" };

    private static readonly IReadOnlySet<string> TextFit = new HashSet<string>(StringComparer.Ordinal)
        { "Text", "SingleSelect", "Formula_Text" };

    /// <summary>True when <paramref name="targetTypeCode"/> can hold values of a parent key of type
    /// <paramref name="keyTypeCode"/> (Record ID# counts as Number; any other key as text-like).</summary>
    public static bool Fits(string keyTypeCode, string targetTypeCode) => keyTypeCode switch
    {
        "Number" or "Currency" or "Percent" or "Rating" or "RecordId" => NumberFit.Contains(targetTypeCode),
        "Date" or "DateTime" => DateFit.Contains(targetTypeCode),
        _ => TextFit.Contains(targetTypeCode),
    };
}
