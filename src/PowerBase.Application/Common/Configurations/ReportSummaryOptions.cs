namespace PowerBase.Application.Common.Configurations;

/// <summary>Settings of the in-memory summary run (Summary / Chart reports that group or aggregate a computed field), from the
/// "Reports:Summary" section. Every value has a default, so the section is optional.</summary>
public sealed class ReportSummaryOptions
{
    public const string SectionName = "Reports:Summary";

    /// <summary>
    /// Id ranges of one run read and projected at the same time, each by its own worker with its own scope.
    /// <b>1</b> (the default) is the sequential loop, which still reads the next batch while it processes the current one.
    /// <b>0</b> is automatic: up to <see cref="MaxAutoWorkers"/> workers, and how many of them work at a moment follows the live load —
    /// one more every <see cref="AutoStepSeconds"/> while the tenant's database (<see cref="AutoGrowBelowLoadPercent"/>) and this API
    /// process (<see cref="AutoMaxCpuPercent"/>) have room, one fewer while either is above its limit. More resources (a bigger database
    /// or API plan, a higher <c>SqlWorkload:HeavyReadsPerTenantDb</c>) therefore show up as more workers without any other change.
    /// <b>2–8</b> is that fixed number of workers, whatever the load.
    /// Every worker holds one heavy-read slot of the tenant's database at a time, so more workers than the per-database limit
    /// (<c>SqlWorkload:HeavyReadsPerTenantDb</c>, 4) only queue. Clamped to 0–8.
    /// </summary>
    public int ParallelWorkers { get; set; } = 1;

    /// <summary>The most workers automatic mode (<see cref="ParallelWorkers"/> = 0) ever uses. Clamped to 1–8.</summary>
    public int MaxAutoWorkers { get; set; } = 8;

    /// <summary>Automatic mode adds a worker only while the tenant database's load (the highest of CPU, data IO and log write in percent,
    /// as <c>HeavyReadGovernor</c> reads it) is below this. An unknown load (not Azure SQL) leaves the decision to the API's CPU.</summary>
    public int AutoGrowBelowLoadPercent { get; set; } = 60;

    /// <summary>Automatic mode takes a worker away while the database's load is at or above this (the governor's own slow-down starts at 80).</summary>
    public int AutoBackOffAtLoadPercent { get; set; } = 80;

    /// <summary>Automatic mode takes a worker away while this API process uses at least this percent of all its cores, and adds none
    /// within 15 points below it (every request of the instance shares those cores).</summary>
    public int AutoMaxCpuPercent { get; set; } = 75;

    /// <summary>Automatic mode takes a worker away while the memory of this API's container is at or above this percent, adds none within
    /// 10 points below it, and falls back to one worker 15 points above it. Every worker holds a batch of records with their lookups in memory.</summary>
    public int AutoMaxMemoryPercent { get; set; } = 70;

    /// <summary>A copy that uses at most <paramref name="maxWorkers"/> workers, in automatic and in fixed mode alike (sequential stays sequential).</summary>
    public ReportSummaryOptions WithWorkerCap(int maxWorkers)
    {
        var cap = Math.Clamp(maxWorkers, 1, 8);
        var copy = (ReportSummaryOptions)MemberwiseClone();
        copy.MaxAutoWorkers = Math.Min(MaxAutoWorkers, cap);
        if (ParallelWorkers > cap) copy.ParallelWorkers = cap;
        return copy;
    }

    /// <summary>Seconds between two changes of the number of workers in automatic mode: the load needs time to show a change.</summary>
    public int AutoStepSeconds { get; set; } = 2;

    /// <summary>A run that takes longer than this many seconds is logged as a warning with its stage breakdown. 0 switches the log off.</summary>
    public double SlowRunSeconds { get; set; } = 30;

    /// <summary>Record ids one worker takes at a time when <see cref="ParallelWorkers"/> is above 1 (workers take the next free range, so a
    /// sparse range does not leave the others waiting).</summary>
    public int RangeIds { get; set; } = 10_000;
}
