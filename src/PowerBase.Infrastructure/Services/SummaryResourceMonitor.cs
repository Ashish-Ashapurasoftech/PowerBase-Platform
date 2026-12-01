using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Reports;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// How many workers of an automatic summary run (<c>Reports:Summary:ParallelWorkers</c> = 0) may work at the moment, for one tenant
/// database. It starts with two and, every <see cref="ReportSummaryOptions.AutoStepSeconds"/> seconds, adds one while there is room
/// and takes one away while there is not (like TCP's congestion window: grow slowly, back off at the first sign of load):
/// <list type="bullet">
/// <item><b>Database</b>: the load <see cref="HeavyReadGovernor"/> last read for the tenant's database (the highest of CPU, data IO and log
/// write in percent). At <see cref="ReportSummaryOptions.AutoBackOffAtLoadPercent"/> or more a worker is taken away; below
/// <see cref="ReportSummaryOptions.AutoGrowBelowLoadPercent"/> one may be added. No reading (not Azure SQL, or nothing read lately)
/// leaves it to the CPU.</item>
/// <item><b>This API process</b>: the share of all its cores it used since the previous reading. At
/// <see cref="ReportSummaryOptions.AutoMaxCpuPercent"/> or more a worker is taken away; none is added within 15 points below it.</item>
/// <item><b>Memory</b>: how full the container's memory is. At <see cref="ReportSummaryOptions.AutoMaxMemoryPercent"/> or more a worker is
/// taken away, none is added within 10 points below it, and 15 points above it one worker is left (a container out of memory is killed).</item>
/// </list>
/// A bigger database or API plan keeps both readings low, so the same setting then uses more workers (up to the caller's maximum and the
/// per-database heavy-read limit) without any change. One instance of this class serves every run of the process.
/// </summary>
public sealed class SummaryResourceMonitor : ISummaryResourceMonitor
{
    private sealed class State
    {
        public readonly object Lock = new();
        public int Current;
        public DateTime LastStep;
    }

    private readonly ReportSummaryOptions _options;
    private readonly Func<long, double?> _databaseLoad;
    private readonly Func<double> _cpuPercent;
    private readonly Func<double> _memoryPercent;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<long, State> _tenants = new();

    public SummaryResourceMonitor(HeavyReadGovernor governor, IOptions<ReportSummaryOptions> options)
        : this(options.Value, governor.LastLoad, new ProcessCpuMeter().Read, () => DateTime.UtcNow, PowerBase.Application.Common.ProcessMemory.LoadPercent)
    {
    }

    /// <param name="databaseLoad">Load of the tenant's database in percent; null = unknown.</param>
    /// <param name="cpuPercent">Share of all this process's cores used since the previous call, in percent.</param>
    /// <param name="memoryPercent">Share of the memory this process's container may use that is in use now, in percent; null = never high.</param>
    internal SummaryResourceMonitor(ReportSummaryOptions options, Func<long, double?> databaseLoad, Func<double> cpuPercent, Func<DateTime> now,
        Func<double>? memoryPercent = null)
    {
        _options = options;
        _databaseLoad = databaseLoad;
        _cpuPercent = cpuPercent;
        _memoryPercent = memoryPercent ?? (() => 0);
        _now = now;
    }

    /// <inheritdoc />
    public int AllowedWorkers(long tenantId, int max)
    {
        max = Math.Max(1, max);
        var state = _tenants.GetOrAdd(tenantId, _ => new State { Current = Math.Min(2, max), LastStep = _now() });
        lock (state.Lock)
        {
            var now = _now();
            if ((now - state.LastStep).TotalSeconds >= Math.Max(1, _options.AutoStepSeconds))
            {
                state.LastStep = now;
                var cpu = _cpuPercent();
                var load = _databaseLoad(tenantId);
                var memory = _memoryPercent();
                var busy = load is { } l && l >= _options.AutoBackOffAtLoadPercent || cpu >= _options.AutoMaxCpuPercent
                           || memory >= _options.AutoMaxMemoryPercent;
                var roomy = (load is null || load < _options.AutoGrowBelowLoadPercent) && cpu < _options.AutoMaxCpuPercent - 15
                            && memory < _options.AutoMaxMemoryPercent - 10;
                if (memory >= _options.AutoMaxMemoryPercent + 15) state.Current = 1;   // nearly out of memory: one worker at once, not one per step
                else if (busy) state.Current--;
                else if (roomy) state.Current++;
            }
            state.Current = Math.Clamp(state.Current, 1, max);
            return state.Current;
        }
    }

    /// <summary>CPU share of this process: processor time used since the previous reading, over the time that passed times the number of cores.</summary>
    private sealed class ProcessCpuMeter
    {
        private readonly object _lock = new();
        private TimeSpan _cpu;
        private long _at;
        private bool _started;

        public double Read()
        {
            lock (_lock)
            {
                using var process = Process.GetCurrentProcess();
                var cpu = process.TotalProcessorTime;
                var at = Stopwatch.GetTimestamp();
                var percent = 0.0;
                if (_started)
                {
                    var seconds = (at - _at) / (double)Stopwatch.Frequency;
                    if (seconds > 0) percent = (cpu - _cpu).TotalSeconds / (seconds * Environment.ProcessorCount) * 100;
                }
                _started = true;
                _cpu = cpu;
                _at = at;
                return Math.Clamp(percent, 0, 100);
            }
        }
    }
}
