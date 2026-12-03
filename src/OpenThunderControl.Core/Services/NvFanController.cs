using OpenThunderControl.Models;
using OpenThunderControl.Native;

namespace OpenThunderControl.Services;

public sealed class NvFanController : IDisposable
{
    private readonly INvApiBackend _backend;
    private readonly bool _ownsBackend;

    public NvFanController()
        : this(CreateDefaultBackend(), ownsBackend: true)
    {
    }

    internal NvFanController(INvApiBackend backend, bool ownsBackend = false)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _ownsBackend = ownsBackend;
    }

    public StatusReport Status(int? gpuIndex = null)
    {
        List<GpuSummary> gpus = [];
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex))
        {
            IReadOnlyList<CoolerInfoEntry> info = SafeFanInfo(gpu.Handle);
            IReadOnlyList<CoolerStatusEntry> status = _backend.GetFanStatus(gpu.Handle);
            IReadOnlyList<CoolerControlEntry> control = _backend.GetFanControl(gpu.Handle);
            IReadOnlyList<ArbiterControlEntry>? arbiters = _backend.GetFanArbitersControl(gpu.Handle);
            bool? fanStop = AggregateFanStop(arbiters);

            Dictionary<uint, CoolerInfoEntry> infoById = info.ToDictionary(e => e.CoolerId);
            Dictionary<uint, CoolerControlEntry> controlById = control.ToDictionary(e => e.CoolerId);

            List<FanChannelState> fans = [];
            foreach (CoolerStatusEntry entry in status)
            {
                controlById.TryGetValue(entry.CoolerId, out CoolerControlEntry? controlEntry);
                infoById.TryGetValue(entry.CoolerId, out CoolerInfoEntry? infoEntry);
                fans.Add(new FanChannelState
                {
                    CoolerId = entry.CoolerId,
                    Mode = controlEntry?.Mode ?? FanControlMode.Auto,
                    Rpm = entry.Rpm,
                    DutyPercent = entry.CurrentLevel,
                    TargetPercent = controlEntry?.Level ?? entry.CurrentLevel,
                    MinPercent = entry.MinLevel,
                    MaxPercent = entry.MaxLevel,
                    MaximumRpm = infoEntry?.MaximumRpm,
                    FanStopEnabled = fanStop
                });
            }

            gpus.Add(new GpuSummary
            {
                Index = gpu.Index,
                Name = _backend.GetFullName(gpu.Handle),
                Pci = _backend.GetPciIds(gpu.Handle),
                TemperatureC = _backend.GetGpuTemperatureC(gpu.Handle),
                Fans = fans
            });
        }

        return new StatusReport { Gpus = gpus };
    }

    public StatusReport SetDuty(uint percent, int? gpuIndex = null, uint? coolerId = null, bool force = false)
    {
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex))
        {
            List<CoolerControlEntry> next = [];
            IReadOnlyList<CoolerStatusEntry> status = _backend.GetFanStatus(gpu.Handle);
            foreach (CoolerControlEntry entry in _backend.GetFanControl(gpu.Handle))
            {
                if (coolerId is not null && entry.CoolerId != coolerId.Value)
                {
                    next.Add(entry);
                    continue;
                }

                CoolerStatusEntry? limits = status.FirstOrDefault(s => s.CoolerId == entry.CoolerId);
                uint duty = percent;
                if (!force && limits is not null)
                {
                    if (percent < limits.MinLevel || percent > limits.MaxLevel)
                    {
                        throw new NvApiException(
                            $"Duty {percent}% is outside cooler {entry.CoolerId} range {limits.MinLevel}..{limits.MaxLevel}%. Pass --force to override.");
                    }
                }

                next.Add(entry with { Level = duty, Mode = FanControlMode.Manual });
            }

            if (coolerId is not null && next.TrueForAll(e => e.CoolerId != coolerId.Value))
            {
                throw new NvApiException($"GPU {gpu.Index} has no cooler {coolerId.Value}.");
            }

            _backend.SetFanControl(gpu.Handle, next);
        }

        return Status(gpuIndex);
    }

    public StatusReport SetAuto(int? gpuIndex = null, uint? coolerId = null)
    {
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex))
        {
            List<CoolerControlEntry> next = [];
            foreach (CoolerControlEntry entry in _backend.GetFanControl(gpu.Handle))
            {
                if (coolerId is not null && entry.CoolerId != coolerId.Value)
                {
                    next.Add(entry);
                    continue;
                }

                next.Add(entry with { Mode = FanControlMode.Auto, Level = 0 });
            }

            if (coolerId is not null && next.TrueForAll(e => e.CoolerId != coolerId.Value))
            {
                throw new NvApiException($"GPU {gpu.Index} has no cooler {coolerId.Value}.");
            }

            _backend.SetFanControl(gpu.Handle, next);
        }

        return Status(gpuIndex);
    }

    public StatusReport SetFanStop(bool enabled, int? gpuIndex = null, uint? coolerId = null)
    {
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex))
        {
            IReadOnlyList<ArbiterControlEntry>? current = _backend.GetFanArbitersControl(gpu.Handle);
            if (current is null)
            {
                throw new NvApiException(
                    $"GPU {gpu.Index} does not expose Client Fan Arbiters, so Fan Stop cannot be changed.");
            }

            List<ArbiterControlEntry> next = [];
            foreach (ArbiterControlEntry entry in current)
            {
                if (coolerId is not null && entry.Index != coolerId.Value)
                {
                    next.Add(entry);
                    continue;
                }

                next.Add(entry with { FanStopEnabled = enabled });
            }

            if (coolerId is not null && next.TrueForAll(e => e.Index != coolerId.Value))
            {
                throw new NvApiException($"GPU {gpu.Index} has no fan-stop arbiter {coolerId.Value}.");
            }

            _backend.SetFanArbitersControl(gpu.Handle, next);
        }

        return Status(gpuIndex);
    }

    public FanControlSession BeginSession(int? gpuIndex = null)
    {
        List<FanSnapshot> snapshots = [];
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex))
        {
            snapshots.Add(new FanSnapshot(
                gpu.Index,
                gpu.Handle,
                _backend.GetFanControl(gpu.Handle),
                _backend.GetFanArbitersControl(gpu.Handle)));
        }

        return new FanControlSession(_backend, snapshots);
    }

    public int ApplyCurveDuty(CurveConfig config, double temperatureC, int previousDuty, int? gpuIndex, uint? coolerId)
    {
        int duty = CurveEvaluator.Evaluate(config, temperatureC, previousDuty);
        if (duty != previousDuty)
        {
            _ = SetDuty((uint)duty, gpuIndex, coolerId, force: true);
        }

        return duty;
    }

    public int? ReadTemperatureC(int gpuIndex)
    {
        GpuHandleInfo gpu = SelectGpus(gpuIndex).Single();
        return _backend.GetGpuTemperatureC(gpu.Handle);
    }

    public void Dispose()
    {
        if (_ownsBackend)
        {
            _backend.Dispose();
        }
    }

    private IReadOnlyList<CoolerInfoEntry> SafeFanInfo(nint gpu)
    {
        try
        {
            return _backend.GetFanInfo(gpu);
        }
        catch (NvApiException)
        {
            return [];
        }
    }

    private static bool? AggregateFanStop(IReadOnlyList<ArbiterControlEntry>? arbiters)
    {
        if (arbiters is null || arbiters.Count == 0)
        {
            return null;
        }

        return arbiters.Any(a => a.FanStopEnabled);
    }

    private IReadOnlyList<GpuHandleInfo> SelectGpus(int? gpuIndex)
    {
        IReadOnlyList<GpuHandleInfo> gpus = _backend.EnumerateGpus();
        if (gpus.Count == 0)
        {
            throw new NvApiException("No NVIDIA GPUs were enumerated by NVAPI.");
        }

        if (gpuIndex is null)
        {
            return gpus;
        }

        GpuHandleInfo? match = gpus.FirstOrDefault(g => g.Index == gpuIndex.Value);
        if (match is null)
        {
            throw new NvApiException($"GPU index {gpuIndex.Value} was not found. {gpus.Count} GPU(s) present.");
        }

        return [match];
    }

    private static INvApiBackend CreateDefaultBackend()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600) || !Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("Live NVAPI fan control requires 64-bit Windows.");
        }

        return NvApiNative.Create();
    }
}

internal sealed record FanSnapshot(
    int GpuIndex,
    nint Handle,
    IReadOnlyList<CoolerControlEntry> Control,
    IReadOnlyList<ArbiterControlEntry>? Arbiters);

public sealed class FanControlSession : IDisposable
{
    private readonly INvApiBackend _backend;
    private readonly IReadOnlyList<FanSnapshot> _snapshots;
    private int _restored;

    internal FanControlSession(INvApiBackend backend, IReadOnlyList<FanSnapshot> snapshots)
    {
        _backend = backend;
        _snapshots = snapshots;
    }

    public void Restore()
    {
        if (Interlocked.Exchange(ref _restored, 1) != 0)
        {
            return;
        }

        foreach (FanSnapshot snapshot in _snapshots)
        {
            try
            {
                _backend.SetFanControl(snapshot.Handle, snapshot.Control);
            }
            catch (Exception)
            {
                try
                {
                    IReadOnlyList<CoolerControlEntry> auto = snapshot.Control
                        .Select(e => e with { Mode = FanControlMode.Auto })
                        .ToArray();
                    _backend.SetFanControl(snapshot.Handle, auto);
                }
                catch (Exception)
                {
                    // Best-effort restore; the process may be exiting.
                }
            }

            if (snapshot.Arbiters is null)
            {
                continue;
            }

            try
            {
                _backend.SetFanArbitersControl(snapshot.Handle, snapshot.Arbiters);
            }
            catch (Exception)
            {
                // Best-effort restore.
            }
        }
    }

    public void Dispose()
    {
        Restore();
    }
}
