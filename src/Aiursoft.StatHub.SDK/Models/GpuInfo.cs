namespace Aiursoft.StatHub.SDK.Models;

/// <summary>Snapshot of the busiest NVIDIA GPU on the host (following nvtop utilization and memory semantics).</summary>
public sealed record GpuInfo(
    double Utilization,
    long? MemoryUsed,
    long? MemoryTotal,
    string? Name = null,
    int Count = 1,
    bool IsUnifiedMemory = false)
{
    public bool IsValid =>
        double.IsFinite(Utilization) && Utilization is >= 0 and <= 100 &&
        Count >= 1 &&
        (!MemoryUsed.HasValue || MemoryUsed.Value >= 0) &&
        (!MemoryTotal.HasValue || MemoryTotal.Value > 0) &&
        (!MemoryUsed.HasValue || !MemoryTotal.HasValue || MemoryUsed.Value <= MemoryTotal.Value);

    public double? MemoryUsedRate =>
        MemoryUsed.HasValue && MemoryTotal is > 0
            ? Math.Clamp(MemoryUsed.Value * 100.0 / MemoryTotal.Value, 0, 100)
            : null;
}
