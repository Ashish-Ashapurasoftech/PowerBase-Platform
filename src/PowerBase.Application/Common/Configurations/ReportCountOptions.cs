namespace PowerBase.Application.Common.Configurations;

/// <summary>Settings of the total shown with a page of records (grid, report), from the "Reports" section. Every value has a default,
/// so the section is optional, and the defaults are today's behaviour.</summary>
public sealed class ReportCountOptions
{
    public const string SectionName = "Reports";

    /// <summary>
    /// <c>Reports:CountCap</c>. <b>0</b> (the default) is today's exact <c>COUNT(*)</c> on every page. A value above zero caps it: a page's
    /// total reads at most this many rows plus one, and a table with more matches answers this number with
    /// <c>totalCountIsCapped = true</c> ("at least this many"). It bounds the cost of the count on a table of millions
    /// (about 0.5-0.8 s per page at 7.2M rows exact). Applies to the record list and to Table reports; nothing else.
    /// </summary>
    public int CountCap { get; set; }
}
