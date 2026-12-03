namespace PowerBase.Application.Common.Configurations;

/// <summary>
/// Next-page prefetch of Table reports ("ResultCache:Prefetch"). After the API has answered page N of a Table report, it reads the next
/// <see cref="PagesAhead"/> pages in the background — as the same user, with the page size that user asked for — and stores them in the
/// report result cache, so a click on "next page" is answered from the cache. Answering a prefetched page prefetches further ahead.
/// Off unless <see cref="Enabled"/>, and only does anything while the report result cache itself is on (<c>ResultCache:Enabled</c>,
/// Redis configured, no read replicas). Prefetched answers are ordinary cache entries: ≤ 60 s, dropped by any data write in the tenant
/// database, never shared between users.
/// </summary>
public sealed class ReportPrefetchOptions
{
    public const string SectionName = "ResultCache:Prefetch";

    /// <summary>Master switch. Off = no page is ever read ahead.</summary>
    public bool Enabled { get; set; }

    /// <summary>How many pages after the one just shown are kept ready (1 = only the next page). 0 = off. Never more than <see cref="MaxPagesAhead"/>.</summary>
    public int PagesAhead { get; set; } = 1;

    /// <summary>Most pages that may be read ahead at once, whatever <see cref="PagesAhead"/> says.</summary>
    public const int MaxPagesAhead = 10;

    /// <summary>Most read-ahead jobs running at the same time in this API instance. Further ones are dropped (reading ahead is best effort).</summary>
    public int MaxConcurrent { get; set; } = 4;

    /// <summary>Same, for one tenant, so one busy tenant cannot use up every slot.</summary>
    public int MaxConcurrentPerTenant { get; set; } = 2;

    /// <summary>A read-ahead job (all its pages) is stopped after this many seconds. A request for a page that is being read ahead waits at most this long for it.</summary>
    public int BudgetSeconds { get; set; } = 30;

    /// <summary>The pages ahead that are really read: <see cref="PagesAhead"/> within 0..<see cref="MaxPagesAhead"/>; 0 when switched off.</summary>
    public int EffectivePagesAhead => Enabled ? Math.Clamp(PagesAhead, 0, MaxPagesAhead) : 0;
}
