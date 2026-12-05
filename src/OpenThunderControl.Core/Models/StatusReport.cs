namespace OpenThunderControl.Models;

public sealed record StatusReport
{
    public required IReadOnlyList<GpuSummary> Gpus { get; init; }
}
