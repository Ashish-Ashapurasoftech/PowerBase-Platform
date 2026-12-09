namespace PowerBase.Application.Common;

/// <summary>How full the memory this API may use is right now. The runtime reads the container's limit (an App Service plan's RAM), so the
/// percent is of that limit, not of the host machine.</summary>
public static class ProcessMemory
{
    /// <returns>0 to 100: the higher of the machine / container load at the last garbage collection and this process's working set,
    /// as a share of the memory available to it. 0 when the limit is unknown.</returns>
    public static double LoadPercent()
    {
        var info = GC.GetGCMemoryInfo();
        var total = info.TotalAvailableMemoryBytes;
        if (total <= 0) return 0;
        var used = Math.Max(info.MemoryLoadBytes, Environment.WorkingSet);
        return Math.Clamp(used * 100.0 / total, 0, 100);
    }
}
