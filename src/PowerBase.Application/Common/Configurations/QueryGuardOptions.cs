namespace PowerBase.Application.Common.Configurations;

/// <summary>What the query guard does with a request that would stream a big table through the API.</summary>
public enum QueryGuardMode
{
    /// <summary>The guard is not consulted: today's behaviour, nothing logged or counted.</summary>
    Off = 0,
    /// <summary>The request runs as ever; what would have been refused is logged (once per table and report or user per minute) and counted.</summary>
    Observe = 1,
    /// <summary>The request is refused with a clear message (HTTP 400) instead of streaming the table.</summary>
    Enforce = 2,
}

/// <summary>
/// The interactive cost guard (T-02), from the "QueryGuard" section. Sorting or filtering by a calculated or encrypted field that has no
/// stored column streams every matching row through the API (<c>MatchStream</c>): on a table of millions that is minutes of work per click.
/// Above <see cref="MaxInteractiveRows"/> estimated rows the guard says so: in <see cref="QueryGuardMode.Observe"/> (the default) it only
/// records it, in <see cref="QueryGuardMode.Enforce"/> it refuses. Every value has a default, so the section is optional.
/// </summary>
public sealed class QueryGuardOptions
{
    public const string SectionName = "QueryGuard";

    /// <summary><c>QueryGuard:Mode</c> = Off | Observe | Enforce. Default <see cref="QueryGuardMode.Observe"/>: nothing is refused.</summary>
    public QueryGuardMode Mode { get; set; } = QueryGuardMode.Observe;

    /// <summary><c>QueryGuard:MaxInteractiveRows</c>: the estimated table size above which an interactive request may not stream the table.
    /// Default 50,000 (the in-memory read limit). A value of zero or less means the default.</summary>
    public int MaxInteractiveRows { get; set; } = DefaultMaxInteractiveRows;

    public const int DefaultMaxInteractiveRows = 50_000;
}
