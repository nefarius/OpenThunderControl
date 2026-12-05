using OpenThunderControl.Models;
using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

internal sealed class FakeNvApiBackend : INvApiBackend
{
    private sealed class GpuState
    {
        public List<CoolerInfoEntry> Info =
        [
            new CoolerInfoEntry(1, 3000),
            new CoolerInfoEntry(2, 3000)
        ];

        public List<CoolerStatusEntry> Status =
        [
            new CoolerStatusEntry(1, 0, 30, 100, 0),
            new CoolerStatusEntry(2, 0, 30, 100, 0)
        ];

        public List<CoolerControlEntry> Control =
        [
            new CoolerControlEntry(1, 0, FanControlMode.Auto),
            new CoolerControlEntry(2, 0, FanControlMode.Auto)
        ];

        public List<ArbiterControlEntry>? Arbiters =
        [
            new ArbiterControlEntry(1, true),
            new ArbiterControlEntry(2, true)
        ];

        public int TemperatureC { get; set; } = 52;

        public PciIdentifiers Pci { get; set; } = new(0x220410DE, 0x1569F278, 0xA1, 0x2204);
    }

    private readonly List<GpuHandleInfo> _enumerated = [new GpuHandleInfo(0, 1)];
    private readonly Dictionary<nint, GpuState> _gpus = new() { [1] = new GpuState() };

    public int TemperatureC
    {
        get => Primary.TemperatureC;
        set => Primary.TemperatureC = value;
    }

    public int SetControlCalls { get; private set; }

    public bool FailGetFanControl { get; set; }

    public nint? FailFanControlHandle { get; set; }

    public void SetPci(int gpuIndex, PciIdentifiers pci)
    {
        GpuHandleInfo gpu = _enumerated.FirstOrDefault(item => item.Index == gpuIndex)
            ?? throw new InvalidOperationException($"GPU index {gpuIndex} does not exist.");
        Gpu(gpu.Handle).Pci = pci;
    }

    public bool FailStatusAfterWrite { get; set; }

    private bool _statusBroken;

    public IReadOnlyList<ArbiterControlEntry>? Arbiters => Primary.Arbiters;

    public void AddGpu(int index, bool withCoolers = true)
    {
        if (_enumerated.Any(gpu => gpu.Index == index))
        {
            throw new InvalidOperationException($"GPU index {index} already exists.");
        }

        nint handle = _gpus.Keys.Max() + 1;
        GpuState state = new();
        if (!withCoolers)
        {
            state.Info = [];
            state.Status = [];
            state.Control = [];
            state.Arbiters = [];
        }

        _enumerated.Add(new GpuHandleInfo(index, handle));
        _gpus[handle] = state;
    }

    public void SetCoolerLevels(int gpuIndex, uint minLevel, uint maxLevel)
    {
        GpuHandleInfo gpu = _enumerated.FirstOrDefault(g => g.Index == gpuIndex)
            ?? throw new InvalidOperationException($"GPU index {gpuIndex} does not exist.");
        GpuState state = Gpu(gpu.Handle);
        state.Status = state.Status
            .Select(status => status with { MinLevel = minLevel, MaxLevel = maxLevel })
            .ToList();
    }

    public void SwapEnumerationHandles(int indexA, int indexB)
    {
        int a = _enumerated.FindIndex(gpu => gpu.Index == indexA);
        int b = _enumerated.FindIndex(gpu => gpu.Index == indexB);
        if (a < 0 || b < 0)
        {
            throw new InvalidOperationException("GPU index does not exist.");
        }

        nint handleA = _enumerated[a].Handle;
        nint handleB = _enumerated[b].Handle;
        _enumerated[a] = _enumerated[a] with { Handle = handleB };
        _enumerated[b] = _enumerated[b] with { Handle = handleA };
    }

    public Queue<bool> SetControlFailures { get; } = new();

    public void AddCooler(uint coolerId)
    {
        GpuState state = Primary;
        state.Info.Add(new CoolerInfoEntry(coolerId, 3000));
        state.Status.Add(new CoolerStatusEntry(coolerId, 0, 30, 100, 0));
        state.Control.Add(new CoolerControlEntry(coolerId, 0, FanControlMode.Auto));
        state.Arbiters?.Add(new ArbiterControlEntry((byte)coolerId, true));
    }

    public void RemoveControlEntry(int gpuIndex, uint coolerId)
    {
        GpuHandleInfo gpu = _enumerated.FirstOrDefault(item => item.Index == gpuIndex)
            ?? throw new InvalidOperationException($"GPU index {gpuIndex} does not exist.");
        Gpu(gpu.Handle).Control.RemoveAll(entry => entry.CoolerId == coolerId);
    }

    public void RemoveCooler(uint coolerId)
    {
        GpuState state = Primary;
        state.Info.RemoveAll(entry => entry.CoolerId == coolerId);
        state.Status.RemoveAll(entry => entry.CoolerId == coolerId);
        state.Control.RemoveAll(entry => entry.CoolerId == coolerId);
        state.Arbiters?.RemoveAll(entry => entry.Index == coolerId);
    }

    public IReadOnlyList<GpuHandleInfo> EnumerateGpus()
    {
        return _enumerated;
    }

    public string GetFullName(nint gpu)
    {
        _ = Gpu(gpu);
        return "NVIDIA GeForce RTX 3090";
    }

    public PciIdentifiers GetPciIds(nint gpu)
    {
        return Gpu(gpu).Pci;
    }

    public int FailTemperatureReads { get; set; }

    public int? GetGpuTemperatureC(nint gpu)
    {
        if (FailTemperatureReads > 0)
        {
            FailTemperatureReads--;
            throw new NvApiException("GPU temperature read failed.");
        }

        return Gpu(gpu).TemperatureC;
    }

    public IReadOnlyList<CoolerInfoEntry> GetFanInfo(nint gpu)
    {
        return Gpu(gpu).Info;
    }

    public IReadOnlyList<CoolerStatusEntry> GetFanStatus(nint gpu)
    {
        if (_statusBroken)
        {
            throw new NvApiException("GetFanStatus failed.");
        }

        return Gpu(gpu).Status;
    }

    public IReadOnlyList<CoolerControlEntry> GetFanControl(nint gpu)
    {
        if (FailGetFanControl || FailFanControlHandle == gpu)
        {
            throw new NvApiException("GetFanControl failed.");
        }

        return Gpu(gpu).Control.ToList();
    }

    public void SetFanControl(nint gpu, IReadOnlyList<CoolerControlEntry> entries)
    {
        SetControlCalls++;
        if (SetControlFailures.Count > 0 && SetControlFailures.Dequeue())
        {
            throw new NvApiException("SetFanControl failed.");
        }

        GpuState state = Gpu(gpu);
        state.Control = entries.ToList();
        _statusBroken |= FailStatusAfterWrite;
        state.Status = state.Status.Select(status =>
        {
            CoolerControlEntry? match = state.Control.FirstOrDefault(c => c.CoolerId == status.CoolerId);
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
        return Gpu(gpu).Arbiters?.ToList();
    }

    public bool FailSetArbiters { get; set; }

    public int FailSetArbitersOnCall { get; set; }

    private int _setArbiterCalls;

    public void SetFanArbitersControl(nint gpu, IReadOnlyList<ArbiterControlEntry> entries)
    {
        _setArbiterCalls++;
        if (FailSetArbiters || _setArbiterCalls == FailSetArbitersOnCall)
        {
            throw new NvApiException("SetFanArbitersControl failed.");
        }

        Gpu(gpu).Arbiters = entries.ToList();
    }

    public void DisableArbiters()
    {
        Primary.Arbiters = null;
    }

    public void Dispose()
    {
    }

    private GpuState Primary => _gpus[1];

    private GpuState Gpu(nint gpu)
    {
        if (!_gpus.TryGetValue(gpu, out GpuState? state))
        {
            throw new NvApiException($"Unknown GPU handle {gpu}.");
        }

        return state;
    }
}
