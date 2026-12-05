using OpenThunderControl.Models;

namespace OpenThunderControl.Services;

internal sealed record GpuHandleInfo(int Index, nint Handle);

internal sealed record CoolerInfoEntry(uint CoolerId, uint MaximumRpm);

internal sealed record CoolerStatusEntry(uint CoolerId, uint Rpm, uint MinLevel, uint MaxLevel, uint CurrentLevel);

internal sealed record CoolerControlEntry(uint CoolerId, uint Level, FanControlMode Mode);

internal sealed record ArbiterControlEntry(byte Index, bool FanStopEnabled);

internal interface INvApiBackend : IDisposable
{
    IReadOnlyList<GpuHandleInfo> EnumerateGpus();

    string GetFullName(nint gpu);

    PciIdentifiers GetPciIds(nint gpu);

    int? GetGpuTemperatureC(nint gpu);

    IReadOnlyList<CoolerInfoEntry> GetFanInfo(nint gpu);

    IReadOnlyList<CoolerStatusEntry> GetFanStatus(nint gpu);

    IReadOnlyList<CoolerControlEntry> GetFanControl(nint gpu);

    void SetFanControl(nint gpu, IReadOnlyList<CoolerControlEntry> entries);

    IReadOnlyList<ArbiterControlEntry>? GetFanArbitersControl(nint gpu);

    void SetFanArbitersControl(nint gpu, IReadOnlyList<ArbiterControlEntry> entries);
}
