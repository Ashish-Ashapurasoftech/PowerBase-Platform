namespace PowerBase.Application.Common.Configurations;

/// <summary>The daily, report-only schema consistency check ("SchemaEngine:ConsistencyCheck" section). Off unless switched on.</summary>
public sealed class SchemaConsistencyOptions
{
    public const string SectionName = "SchemaEngine:ConsistencyCheck";

    /// <summary>Off by default: it reads every tenant database once a run, so it is switched on per environment on purpose.</summary>
    public bool Enabled { get; set; }

    public int IntervalHours { get; set; } = 24;

    /// <summary>Wait after start-up before the first run, so a deploy's warm-up is not slowed.</summary>
    public int InitialDelayMinutes { get; set; } = 15;

    /// <summary>Command timeout of one tenant's check.</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;
}
