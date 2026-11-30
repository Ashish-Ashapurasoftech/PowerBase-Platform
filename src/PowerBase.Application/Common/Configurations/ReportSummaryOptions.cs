namespace PowerBase.Application.Common.Configurations;

/// <summary>Settings of the in-memory summary run (Summary / Chart reports that group or aggregate a computed field), from the
/// "Reports:Summary" section. Every value has a default, so the section is optional.</summary>
public sealed class ReportSummaryOptions
{
    public const string SectionName = "Reports:Summary";

    /// <summary>
    /// Id ranges of one run read and projected at the same time, each by its own worker with its own scope. 1 (the default) is the
    /// sequential loop, which still reads the next batch while it processes the current one. Raise it only after the sequential run is
    /// measured: every worker holds one heavy-read slot of the tenant's database at a time, so values above the per-database limit
    /// (<c>SqlWorkload:HeavyReadsPerTenantDb</c>, 4) only queue, and a database already at its Data IO limit gets slower, not faster.
    /// Clamped to 1–8.
    /// </summary>
    public int ParallelWorkers { get; set; } = 1;

    /// <summary>A run that takes longer than this many seconds is logged as a warning with its stage breakdown. 0 switches the log off.</summary>
    public double SlowRunSeconds { get; set; } = 30;

    /// <summary>Record ids one worker takes at a time when <see cref="ParallelWorkers"/> is above 1 (workers take the next free range, so a
    /// sparse range does not leave the others waiting).</summary>
    public int RangeIds { get; set; } = 10_000;
}
