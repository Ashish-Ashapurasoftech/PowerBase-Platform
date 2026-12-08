using System.Runtime;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common;
using PowerBase.Application.RuntimeCache;

namespace PowerBase.API.Workers;

/// <summary>Settings of <see cref="MemoryTrimmer"/>, from the "MemoryTrim" section. Every value has a default.</summary>
public sealed class MemoryTrimOptions
{
    public const string SectionName = "MemoryTrim";

    /// <summary>Give memory back to the operating system when it is high and nothing heavy is running.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds between two looks at the memory of this process.</summary>
    public int CheckSeconds { get; set; } = 30;

    /// <summary>Trim only while the container's memory is at or above this percent.</summary>
    public int TrimAbovePercent { get; set; } = 60;

    /// <summary>The least minutes between two trims: a trim pauses the process for a moment, so it is never done in a loop.</summary>
    public int MinMinutesBetween { get; set; } = 2;
}

/// <summary>
/// The .NET runtime keeps memory it has freed (a big cache build leaves gigabytes behind) until the container is nearly full; a server in
/// that state spends its time in garbage collection and answers in jerks, and the autoscale memory rule never lets the plan scale back in.
/// While the memory of this container is high and no cache build range is running, this runs one blocking, compacting collection that
/// decommits what is free. If memory stays high afterwards it is live data, which is logged as a warning.
/// </summary>
public sealed class MemoryTrimmer : BackgroundService
{
    private readonly IOptions<MemoryTrimOptions> _options;
    private readonly ILogger<MemoryTrimmer> _logger;
    private readonly Func<double> _memoryPercent;
    private readonly Func<int> _activeBuildRanges;
    private readonly Action _trim;
    private readonly Func<DateTime> _now;
    private DateTime _lastTrim = DateTime.MinValue;

    public MemoryTrimmer(RuntimeBuildLimiter limiter, IOptions<MemoryTrimOptions> options, ILogger<MemoryTrimmer> logger)
        : this(options, logger, ProcessMemory.LoadPercent, () => limiter.Active, Collect, () => DateTime.UtcNow)
    {
    }

    internal MemoryTrimmer(IOptions<MemoryTrimOptions> options, ILogger<MemoryTrimmer> logger, Func<double> memoryPercent,
        Func<int> activeBuildRanges, Action trim, Func<DateTime> now)
    {
        _options = options;
        _logger = logger;
        _memoryPercent = memoryPercent;
        _activeBuildRanges = activeBuildRanges;
        _trim = trim;
        _now = now;
    }

    /// <summary>One blocking, compacting collection that also compacts the large object heap and decommits free memory.</summary>
    private static void Collect()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }

    /// <summary>One look at the memory. True when it trimmed.</summary>
    internal bool Tick()
    {
        var o = _options.Value;
        if (!o.Enabled) return false;
        var now = _now();
        if (now - _lastTrim < TimeSpan.FromMinutes(Math.Max(1, o.MinMinutesBetween))) return false;
        if (_activeBuildRanges() > 0) return false;   // a build holds a lot of memory on purpose: not while it runs
        var before = _memoryPercent();
        if (before < o.TrimAbovePercent) return false;

        _trim();
        _lastTrim = now;
        var after = _memoryPercent();
        if (after >= o.TrimAbovePercent && before - after < 5)
            _logger.LogWarning("Memory trim freed little: {Before:0}% -> {After:0}% of the container. The memory is live data, not freed memory the runtime kept.", before, after);
        else
            _logger.LogInformation("Memory trimmed: {Before:0}% -> {After:0}% of the container.", before, after);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _options.Value.CheckSeconds)), stoppingToken); }
            catch (OperationCanceledException) { return; }
            try { Tick(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Memory trim failed.");
            }
        }
    }
}
