namespace OpenThunderControl.Models;

public sealed record GpuSummary
{
    public required int Index { get; init; }

    public required string Name { get; init; }

    public required PciIdentifiers Pci { get; init; }

    public int? TemperatureC { get; init; }

    public required IReadOnlyList<FanChannelState> Fans { get; init; }
}
