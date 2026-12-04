using OpenThunderControl.Models;
using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

internal sealed class FakeNvApiBackend : INvApiBackend
{
    private readonly nint _gpu = 1;
    private List<CoolerInfoEntry> _info =
    [
        new CoolerInfoEntry(1, 3000),
        new CoolerInfoEntry(2, 3000)
    ];
    private List<CoolerStatusEntry> _status =
    [
        new CoolerStatusEntry(1, 0, 30, 100, 0),
        new CoolerStatusEntry(2, 0, 30, 100, 0)
    ];
    private List<CoolerControlEntry> _control =
    [
        new CoolerControlEntry(1, 0, FanControlMode.Auto),
        new CoolerControlEntry(2, 0, FanControlMode.Auto)
    ];
    private List<ArbiterControlEntry>? _arbiters =
    [
        new ArbiterControlEntry(1, true),
        new ArbiterControlEntry(2, true)
    ];

    public int TemperatureC { get; set; } = 52;

    public int SetControlCalls { get; private set; }

    public bool FailGetFanControl { get; set; }

    public IReadOnlyList<ArbiterControlEntry>? Arbiters => _arbiters;

    public IReadOnlyList<GpuHandleInfo> EnumerateGpus()
    {
        return [new GpuHandleInfo(0, _gpu)];
    }

    public string GetFullName(nint gpu)
    {
        return "NVIDIA GeForce RTX 3090";
    }

    public PciIdentifiers GetPciIds(nint gpu)
    {
        return new PciIdentifiers(0x220410DE, 0x1569F278, 0xA1, 0x2204);
    }

    public int? GetGpuTemperatureC(nint gpu)
    {
        return TemperatureC;
    }

    public IReadOnlyList<CoolerInfoEntry> GetFanInfo(nint gpu)
    {
        return _info;
    }

    public IReadOnlyList<CoolerStatusEntry> GetFanStatus(nint gpu)
    {
        return _status;
    }

    public IReadOnlyList<CoolerControlEntry> GetFanControl(nint gpu)
    {
        if (FailGetFanControl)
        {
            throw new NvApiException("GetFanControl failed.");
        }

        return _control;
    }

    public void SetFanControl(nint gpu, IReadOnlyList<CoolerControlEntry> entries)
    {
        SetControlCalls++;
        _control = entries.ToList();
        _status = _status.Select(status =>
        {
            CoolerControlEntry? match = _control.FirstOrDefault(c => c.CoolerId == status.CoolerId);
            if (match is null)
            {
                return status;
            }

            uint duty = match.Mode == FanControlMode.Auto ? 0 : match.Level;
            uint rpm = duty == 0 ? 0 : 800 + (duty * 20);
            return status with { CurrentLevel = duty, Rpm = rpm };
        }).ToList();
    }

    public IReadOnlyList<ArbiterControlEntry>? GetFanArbitersControl(nint gpu)
    {
        return _arbiters;
    }

    public void SetFanArbitersControl(nint gpu, IReadOnlyList<ArbiterControlEntry> entries)
    {
        _arbiters = entries.ToList();
    }

    public void DisableArbiters()
    {
        _arbiters = null;
    }

    public void Dispose()
    {
    }
}
