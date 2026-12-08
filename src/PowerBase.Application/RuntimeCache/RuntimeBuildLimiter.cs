using PowerBase.Application.Common;

namespace PowerBase.Application.RuntimeCache;

/// <summary>
/// One per process, shared by every cache build in it (the report's priority job and the app-wide job run side by side). A range of ids is
/// worked out only while it holds a lease: at most <c>MaxWorkers</c> leases at a time, and none beyond the first while the container's memory
/// is high. A build that runs out of memory takes the whole API down with it (the container is killed), so this is what keeps a long build
/// from ever being bigger than the API can carry.
/// </summary>
public sealed class RuntimeBuildLimiter
{
    private readonly object _lock = new();
    private readonly Func<double> _memoryPercent;
    private readonly TimeSpan _poll;
    private int _active;

    public RuntimeBuildLimiter() : this(ProcessMemory.LoadPercent, TimeSpan.FromMilliseconds(500)) { }

    internal RuntimeBuildLimiter(Func<double> memoryPercent, TimeSpan poll)
    {
        _memoryPercent = memoryPercent;
        _poll = poll;
    }

    /// <summary>Ranges holding a lease right now.</summary>
    public int Active { get { lock (_lock) return _active; } }

    /// <summary>Waits for a free lease. The first one is granted at once whatever the memory is, so the build always moves on.</summary>
    public async Task<IDisposable> AcquireAsync(int max, int highMemoryPercent, CancellationToken ct)
    {
        max = Math.Max(1, max);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (_active == 0 || (_active < max && _memoryPercent() < highMemoryPercent))
                {
                    _active++;
                    return new Lease(this);
                }
            }
            await Task.Delay(_poll, ct);
        }
    }

    private void Release()
    {
        lock (_lock) _active--;
    }

    private sealed class Lease(RuntimeBuildLimiter owner) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release();
        }
    }
}
