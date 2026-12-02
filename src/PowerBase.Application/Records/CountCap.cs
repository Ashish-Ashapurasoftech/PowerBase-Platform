using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;

namespace PowerBase.Application.Records;

/// <summary>The optional cap on a page's total (<see cref="ReportCountOptions.CountCap"/>): off by default, so the total stays exact.</summary>
public static class CountCap
{
    /// <summary>The cap to pass to <c>CountAsync</c>: null (exact) unless <c>Reports:CountCap</c> is above zero.</summary>
    public static int? From(IOptions<ReportCountOptions>? options) => From(options?.Value);

    /// <inheritdoc cref="From(IOptions{ReportCountOptions}?)"/>
    public static int? From(ReportCountOptions? options) => options?.CountCap is > 0 and var cap ? cap : null;

    /// <summary>What a count read with <paramref name="cap"/> (at most cap + 1 rows) means: the exact count when it did not pass the
    /// cap, else the cap itself and <c>IsCapped</c> - "at least this many". A skipped count (negative) and an exact read are returned as they are.</summary>
    public static (int Total, bool IsCapped) Apply(int counted, int? cap) =>
        cap is { } c && counted > c ? (c, true) : (counted, false);
}
