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

    public IReadOnlyList<int> GetGpuIndexes(int? gpuIndex = null)
    {
        return SelectGpus(gpuIndex).Select(gpu => gpu.Index).ToArray();
    }

    public FanControlSession BeginSession(int? gpuIndex = null, uint? coolerId = null, bool restoreArbiters = false)
    {
        List<FanSnapshot> snapshots = [];
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex))
        {
            snapshots.Add(new FanSnapshot(
                gpu.Index,
                gpu.Handle,
                _backend.GetFanControl(gpu.Handle),
                restoreArbiters ? _backend.GetFanArbitersControl(gpu.Handle) : null,
                coolerId,
                restoreArbiters));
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
    IReadOnlyList<ArbiterControlEntry>? Arbiters,
    uint? CoolerId,
    bool RestoreArbiters);

public readonly record struct RestoreResult(
    bool Attempted,
    bool PreviousPolicy,
    bool AutoFallback,
    bool Failed,
    string? Error)
{
    public static RestoreResult NotAttempted { get; } = new(false, false, false, false, null);
}

public sealed class FanControlSession : IDisposable
{
    private readonly INvApiBackend _backend;
    private readonly IReadOnlyList<FanSnapshot> _snapshots;
    private int _restored;
    private RestoreResult _lastRestore = RestoreResult.NotAttempted;

    internal FanControlSession(INvApiBackend backend, IReadOnlyList<FanSnapshot> snapshots)
    {
        _backend = backend;
        _snapshots = snapshots;
    }

    public bool IsRestored => Volatile.Read(ref _restored) != 0;

    public RestoreResult LastRestore => _lastRestore;

    public RestoreResult Restore()
    {
        if (Interlocked.Exchange(ref _restored, 1) != 0)
        {
            return _lastRestore;
        }

        bool previousOk = true;
        bool autoFallback = false;
        bool failed = false;
        List<string> errors = [];

        foreach (FanSnapshot snapshot in _snapshots)
        {
            IReadOnlyList<CoolerControlEntry> toWrite = MergeControl(snapshot);
            try
            {
                _backend.SetFanControl(snapshot.Handle, toWrite);
            }
            catch (Exception ex)
            {
                previousOk = false;
                try
                {
                    _backend.SetFanControl(snapshot.Handle, ToAuto(toWrite, snapshot.CoolerId));
                    autoFallback = true;
                }
                catch (Exception fallbackEx)
                {
                    failed = true;
                    errors.Add(
                        $"GPU {snapshot.GpuIndex} control restore failed ({ex.Message}); auto fallback failed ({fallbackEx.Message}).");
                }
            }

            if (!snapshot.RestoreArbiters || snapshot.Arbiters is null)
            {
                continue;
            }

            try
            {
                _backend.SetFanArbitersControl(snapshot.Handle, snapshot.Arbiters);
            }
            catch (Exception ex)
            {
                failed = true;
                errors.Add($"GPU {snapshot.GpuIndex} Fan Stop restore failed ({ex.Message}).");
            }
        }

        _lastRestore = new RestoreResult(
            Attempted: true,
            PreviousPolicy: previousOk && !autoFallback && !failed,
            AutoFallback: autoFallback && !failed,
            Failed: failed,
            Error: errors.Count == 0 ? null : string.Join(" ", errors));
        return _lastRestore;
    }

    public void Dispose()
    {
        _ = Restore();
    }

    private IReadOnlyList<CoolerControlEntry> MergeControl(FanSnapshot snapshot)
    {
        IReadOnlyList<CoolerControlEntry> live;
        try
        {
            live = _backend.GetFanControl(snapshot.Handle);
        }
        catch (Exception)
        {
            return snapshot.Control;
        }

        List<CoolerControlEntry> merged = [];
        foreach (CoolerControlEntry entry in live)
        {
            if (snapshot.CoolerId is uint id && entry.CoolerId != id)
            {
                merged.Add(entry);
                continue;
            }

            CoolerControlEntry? snap = snapshot.Control.FirstOrDefault(c => c.CoolerId == entry.CoolerId);
            merged.Add(snap ?? entry);
        }

        return merged.Count > 0 ? merged : snapshot.Control;
    }

    private static IReadOnlyList<CoolerControlEntry> ToAuto(IReadOnlyList<CoolerControlEntry> entries, uint? coolerId)
    {
        return entries
            .Select(entry =>
                coolerId is uint id && entry.CoolerId != id
                    ? entry
                    : entry with { Mode = FanControlMode.Auto, Level = 0 })
            .ToArray();
    }
}
