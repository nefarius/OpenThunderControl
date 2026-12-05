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

    public StatusReport Status(int? gpuIndex = null, FanControlSession? session = null)
    {
        List<GpuSummary> gpus = [];
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex, session))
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

    internal IReadOnlyList<GpuSummary> ReadConfirmationInventory(IReadOnlyList<PendingTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        HashSet<PciIdentifiers> neededPci = [];
        HashSet<int> neededIndexes = [];
        foreach (PendingTarget target in targets)
        {
            if (target.Pci is PciIdentifiers pci)
            {
                neededPci.Add(pci);
            }
            else if (target.GpuIndex is int index)
            {
                neededIndexes.Add(index);
            }
        }

        List<GpuSummary> inventory = [];
        foreach (GpuHandleInfo gpu in _backend.EnumerateGpus())
        {
            PciIdentifiers pci = _backend.GetPciIds(gpu.Handle);
            bool selected = neededPci.Contains(pci) || neededIndexes.Contains(gpu.Index);
            inventory.Add(new GpuSummary
            {
                Index = gpu.Index,
                Name = selected ? _backend.GetFullName(gpu.Handle) : string.Empty,
                Pci = pci,
                Fans = selected ? ReadFans(gpu.Handle) : []
            });
        }

        return inventory;
    }

    private List<FanChannelState> ReadFans(nint gpu)
    {
        IReadOnlyList<CoolerStatusEntry> status = _backend.GetFanStatus(gpu);
        IReadOnlyList<CoolerControlEntry> control = _backend.GetFanControl(gpu);
        Dictionary<uint, CoolerControlEntry> controlById = control.ToDictionary(entry => entry.CoolerId);
        List<FanChannelState> fans = [];
        foreach (CoolerStatusEntry entry in status)
        {
            controlById.TryGetValue(entry.CoolerId, out CoolerControlEntry? controlEntry);
            fans.Add(new FanChannelState
            {
                CoolerId = entry.CoolerId,
                // A missing control entry is not evidence that the cooler is automatic.
                Mode = controlEntry?.Mode ?? FanControlMode.Manual,
                Rpm = entry.Rpm,
                DutyPercent = entry.CurrentLevel,
                TargetPercent = controlEntry?.Level ?? entry.CurrentLevel,
                MinPercent = entry.MinLevel,
                MaxPercent = entry.MaxLevel
            });
        }

        return fans;
    }

    public StatusReport SetDuty(
        uint percent,
        int? gpuIndex = null,
        uint? coolerId = null,
        bool force = false,
        FanControlSession? session = null)
    {
        IReadOnlyList<GpuHandleInfo> live = SelectLiveGpus(gpuIndex);
        IReadOnlyList<GpuHandleInfo> gpus = session is null ? live : session.BindToCapturedHandles(live);
        Dictionary<int, IReadOnlyList<CoolerControlEntry>> planned = [];
        foreach (GpuHandleInfo gpu in gpus)
        {
            IReadOnlyList<CoolerControlEntry> plan = BuildDutyWrite(gpu, percent, coolerId, force);
            session?.EnsureCapturedCoolers(gpu, plan, coolerId);
            planned[gpu.Index] = plan;
        }

        void WriteOne(GpuHandleInfo gpu)
        {
            _backend.SetFanControl(gpu.Handle, planned[gpu.Index]);
        }

        if (session is not null)
        {
            // Pass the live enumeration so the session can refuse a handle that diverged from capture.
            session.ExecuteWrite(this, live, coolerId, liveGpu => WriteOne(gpus.First(g => g.Index == liveGpu.Index)));
        }
        else
        {
            WriteEach(gpus, "duty write", $"Run '{WithFan("otc auto", coolerId)}' to revert.", WriteOne);
        }

        return StatusAfterWrite(gpuIndex, session);
    }

    public StatusReport SetAuto(int? gpuIndex = null, uint? coolerId = null)
    {
        IReadOnlyList<GpuHandleInfo> gpus = SelectGpus(gpuIndex);
        Dictionary<int, IReadOnlyList<CoolerControlEntry>> planned = [];
        foreach (GpuHandleInfo gpu in gpus)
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

            planned[gpu.Index] = next;
        }

        WriteEach(
            gpus,
            "auto write",
            $"Re-run '{WithFan("otc auto", coolerId)}' to finish reverting.",
            gpu => _backend.SetFanControl(gpu.Handle, planned[gpu.Index]));
        return StatusAfterWrite(gpuIndex);
    }

    /// <summary>
    /// Sets Fan Stop. A session argument is accepted only when that session captured the previous Fan Stop state.
    /// </summary>
    public StatusReport SetFanStop(
        bool enabled,
        int? gpuIndex = null,
        uint? coolerId = null,
        FanControlSession? session = null)
    {
        IReadOnlyList<GpuHandleInfo> live = SelectLiveGpus(gpuIndex);
        IReadOnlyList<GpuHandleInfo> gpus = session is null ? live : session.BindToCapturedHandles(live);
        Dictionary<int, IReadOnlyList<ArbiterControlEntry>> planned = [];
        foreach (GpuHandleInfo gpu in gpus)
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

            planned[gpu.Index] = next;
        }

        if (session is not null)
        {
            session.RequireCapturedArbiters(gpus);
            session.ExecuteWrite(
                this,
                live,
                coolerId,
                liveGpu =>
                {
                    GpuHandleInfo bound = gpus.First(gpu => gpu.Index == liveGpu.Index);
                    _backend.SetFanArbitersControl(bound.Handle, planned[bound.Index]);
                });
        }
        else
        {
            WriteEach(
                gpus,
                "Fan Stop write",
                $"Re-run '{WithFan($"otc fan-stop {(enabled ? "on" : "off")}", coolerId)}' to apply the same setting everywhere.",
                gpu => _backend.SetFanArbitersControl(gpu.Handle, planned[gpu.Index]));
        }

        return StatusAfterWrite(gpuIndex, session);
    }

    private static string WithFan(string command, uint? coolerId) =>
        coolerId is uint id ? $"{command} --fan {id}" : command;

    private static void WriteEach(
        IReadOnlyList<GpuHandleInfo> gpus,
        string what,
        string recoveryHint,
        Action<GpuHandleInfo> write)
    {
        List<int> written = [];
        foreach (GpuHandleInfo gpu in gpus)
        {
            try
            {
                write(gpu);
            }
            catch (Exception ex) when (written.Count > 0)
            {
                throw new NvApiException(
                    $"GPU {gpu.Index} {what} failed ({ex.Message}); GPU(s) {string.Join(", ", written)} were already changed. {recoveryHint}",
                    ex);
            }

            written.Add(gpu.Index);
        }
    }

    private StatusReport StatusAfterWrite(int? gpuIndex, FanControlSession? session = null)
    {
        try
        {
            return Status(gpuIndex, session);
        }
        catch (Exception ex)
        {
            throw new NvApiException(
                $"The fan change was applied, but reading status back failed ({ex.Message}).",
                ex);
        }
    }

    public IReadOnlyList<int> GetGpuIndexes(int? gpuIndex = null)
    {
        return SelectGpus(gpuIndex).Select(gpu => gpu.Index).ToArray();
    }

    public FanControlSession BeginSession(int? gpuIndex = null, uint? coolerId = null, bool restoreArbiters = false)
    {
        List<FanSnapshot> snapshots = [];
        List<CapturedGpu> captured = [];
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex))
        {
            IReadOnlyList<CoolerControlEntry> control = _backend.GetFanControl(gpu.Handle);
            if (coolerId is uint id && !control.Any(entry => entry.CoolerId == id))
            {
                throw new NvApiException($"GPU {gpu.Index} has no cooler {id}.");
            }

            captured.Add(new CapturedGpu(gpu.Index, _backend.GetPciIds(gpu.Handle)));
            snapshots.Add(new FanSnapshot(
                gpu.Index,
                gpu.Handle,
                control,
                restoreArbiters ? _backend.GetFanArbitersControl(gpu.Handle) : null,
                coolerId,
                restoreArbiters));
        }

        return new FanControlSession(this, _backend, snapshots, captured);
    }

    public int ApplyCurveDuty(
        CurveConfig config,
        double temperatureC,
        int previousDuty,
        int? gpuIndex,
        uint? coolerId,
        FanControlSession? session = null)
    {
        uint duty = ClampToDeviceRange(
            gpuIndex,
            coolerId,
            (uint)CurveEvaluator.Evaluate(config, temperatureC, previousDuty),
            session);
        if (!HasManualDuty(gpuIndex, coolerId, duty, session))
        {
            _ = SetDuty(duty, gpuIndex, coolerId, force: false, session);
        }

        return (int)duty;
    }

    private IReadOnlyList<CoolerControlEntry> BuildDutyWrite(
        GpuHandleInfo gpu,
        uint percent,
        uint? coolerId,
        bool force)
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
            if (!force && limits is not null && (percent < limits.MinLevel || percent > limits.MaxLevel))
            {
                throw new NvApiException(
                    $"Duty {percent}% is outside cooler {entry.CoolerId} range {limits.MinLevel}..{limits.MaxLevel}%. Pass --force to override.");
            }

            next.Add(entry with { Level = percent, Mode = FanControlMode.Manual });
        }

        if (coolerId is not null && next.TrueForAll(e => e.CoolerId != coolerId.Value))
        {
            throw new NvApiException($"GPU {gpu.Index} has no cooler {coolerId.Value}.");
        }

        return next;
    }

    private uint ClampToDeviceRange(
        int? gpuIndex,
        uint? coolerId,
        uint duty,
        FanControlSession? session = null)
    {
        uint min = 0;
        uint max = 100;
        bool any = false;
        foreach (GpuHandleInfo gpu in SelectGpus(gpuIndex, session))
        {
            IReadOnlyList<CoolerStatusEntry> status = _backend.GetFanStatus(gpu.Handle);
            foreach (CoolerControlEntry entry in _backend.GetFanControl(gpu.Handle))
            {
                if (coolerId is not null && entry.CoolerId != coolerId.Value)
                {
                    continue;
                }

                CoolerStatusEntry? limits = status.FirstOrDefault(s => s.CoolerId == entry.CoolerId);
                if (limits is null)
                {
                    continue;
                }

                if (!any)
                {
                    min = limits.MinLevel;
                    max = limits.MaxLevel;
                    any = true;
                }
                else
                {
                    min = Math.Max(min, limits.MinLevel);
                    max = Math.Min(max, limits.MaxLevel);
                }
            }
        }

        if (!any || min > max)
        {
            return duty;
        }

        return Math.Clamp(duty, min, max);
    }

    private bool HasManualDuty(
        int? gpuIndex,
        uint? coolerId,
        uint duty,
        FanControlSession? session = null)
    {
        IReadOnlyList<GpuHandleInfo> gpus = SelectGpus(gpuIndex, session);
        if (gpus.Count == 0)
        {
            return false;
        }

        foreach (GpuHandleInfo gpu in gpus)
        {
            bool gpuMatched = false;
            foreach (CoolerControlEntry entry in _backend.GetFanControl(gpu.Handle))
            {
                if (coolerId is not null && entry.CoolerId != coolerId.Value)
                {
                    continue;
                }

                gpuMatched = true;
                if (entry.Mode != FanControlMode.Manual || entry.Level != duty)
                {
                    return false;
                }
            }

            if (!gpuMatched)
            {
                return false;
            }
        }

        return true;
    }

    public int? ReadTemperatureC(int gpuIndex, FanControlSession? session = null)
    {
        GpuHandleInfo gpu = SelectGpus(gpuIndex, session).Single();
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

    private IReadOnlyList<GpuHandleInfo> SelectGpus(int? gpuIndex, FanControlSession? session = null)
    {
        IReadOnlyList<GpuHandleInfo> gpus = SelectLiveGpus(gpuIndex);
        return session is null ? gpus : session.BindToCapturedHandles(gpus);
    }

    private IReadOnlyList<GpuHandleInfo> SelectLiveGpus(int? gpuIndex)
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
    private readonly NvFanController _owner;
    private readonly INvApiBackend _backend;
    private readonly IReadOnlyList<FanSnapshot> _snapshots;
    private readonly IReadOnlyList<CapturedGpu> _capturedGpus;
    private readonly object _restoreGate = new();
    private readonly HashSet<int> _changedGpus = [];
    private readonly HashSet<int> _fallbackGpus = [];
    private readonly HashSet<int> _controlRestoredGpus = [];
    private bool _restoreStarted;
    private bool _forceAutomatic;
    private bool _restoreCompleted;
    private RestoreResult _lastRestore = RestoreResult.NotAttempted;

    internal FanControlSession(
        NvFanController owner,
        INvApiBackend backend,
        IReadOnlyList<FanSnapshot> snapshots,
        IReadOnlyList<CapturedGpu> capturedGpus)
    {
        _owner = owner;
        _backend = backend;
        _snapshots = snapshots;
        _capturedGpus = capturedGpus;
    }

    internal IReadOnlyList<CapturedGpu> CapturedGpus => _capturedGpus;

    public IReadOnlyList<int> CapturedGpuIndexes
    {
        get
        {
            int[] indexes = new int[_snapshots.Count];
            for (int i = 0; i < _snapshots.Count; i++)
            {
                indexes[i] = _snapshots[i].GpuIndex;
            }

            return indexes;
        }
    }

    public bool IsRestored
    {
        get
        {
            lock (_restoreGate)
            {
                return _restoreCompleted;
            }
        }
    }

    /// <summary>True once a restore has begun; recovery may still retry, but new duty writes are rejected.</summary>
    public bool WritesClosed
    {
        get
        {
            lock (_restoreGate)
            {
                return _restoreStarted || _restoreCompleted;
            }
        }
    }

    public RestoreResult LastRestore
    {
        get
        {
            lock (_restoreGate)
            {
                return _lastRestore;
            }
        }
    }

    public bool HasChanges
    {
        get
        {
            lock (_restoreGate)
            {
                return _changedGpus.Count > 0;
            }
        }
    }

    internal void ExecuteWrite(
        NvFanController owner,
        IReadOnlyList<GpuHandleInfo> gpus,
        uint? coolerId,
        Action<GpuHandleInfo> write)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(gpus);
        ArgumentNullException.ThrowIfNull(write);

        lock (_restoreGate)
        {
            if (_restoreCompleted)
            {
                throw new NvApiException("Fan session already restored; duty write rejected.");
            }

            if (_restoreStarted)
            {
                throw new NvApiException("Fan session restore is in progress; duty write rejected.");
            }

            if (!ReferenceEquals(owner, _owner))
            {
                throw new NvApiException("Fan session does not belong to this controller.");
            }

            foreach (GpuHandleInfo gpu in gpus)
            {
                FanSnapshot? snap = _snapshots.FirstOrDefault(s => s.GpuIndex == gpu.Index);
                if (snap is null)
                {
                    throw new NvApiException($"GPU {gpu.Index} is outside the fan session scope.");
                }

                if (snap.Handle != gpu.Handle)
                {
                    throw new NvApiException(
                        $"GPU {gpu.Index} handle changed during the fan session; refusing duty write.");
                }

                if (snap.CoolerId is uint captured && coolerId != captured)
                {
                    throw new NvApiException(
                        coolerId is null
                            ? $"Fan session is limited to cooler {captured}; refusing to write all coolers."
                            : $"Cooler {coolerId.Value} is outside the fan session scope (captured cooler {captured}).");
                }
            }

            foreach (GpuHandleInfo gpu in gpus)
            {
                write(gpu);
                _changedGpus.Add(gpu.Index);
            }
        }
    }

    internal void EnsureCapturedCoolers(
        GpuHandleInfo gpu,
        IReadOnlyList<CoolerControlEntry> planned,
        uint? coolerId)
    {
        FanSnapshot? snap = _snapshots.FirstOrDefault(s => s.GpuIndex == gpu.Index);
        if (snap is null)
        {
            throw new NvApiException($"GPU {gpu.Index} is outside the fan session scope.");
        }

        foreach (CoolerControlEntry entry in planned)
        {
            if (coolerId is not null && entry.CoolerId != coolerId.Value)
            {
                continue;
            }

            if (snap.Control.All(captured => captured.CoolerId != entry.CoolerId))
            {
                throw new NvApiException(
                    $"GPU {gpu.Index} cooler {entry.CoolerId} appeared after the fan session started; refusing to write it without a captured baseline.");
            }
        }
    }

    internal IReadOnlyList<GpuHandleInfo> BindToCapturedHandles(IReadOnlyList<GpuHandleInfo> requested)
    {
        ArgumentNullException.ThrowIfNull(requested);

        GpuHandleInfo[] bound = new GpuHandleInfo[requested.Count];
        for (int i = 0; i < requested.Count; i++)
        {
            GpuHandleInfo gpu = requested[i];
            FanSnapshot? snap = _snapshots.FirstOrDefault(s => s.GpuIndex == gpu.Index);
            if (snap is null)
            {
                throw new NvApiException($"GPU {gpu.Index} is outside the fan session scope.");
            }

            bound[i] = gpu with { Handle = snap.Handle };
        }

        return bound;
    }

    internal void RequireCapturedArbiters(IReadOnlyList<GpuHandleInfo> gpus)
    {
        foreach (GpuHandleInfo gpu in gpus)
        {
            FanSnapshot? snapshot = _snapshots.FirstOrDefault(item => item.GpuIndex == gpu.Index);
            if (snapshot is null || !snapshot.RestoreArbiters)
            {
                throw new NvApiException(
                    $"GPU {gpu.Index} Fan Stop cannot be changed through a session that did not capture the previous Fan Stop state.");
            }
        }
    }

    public RestoreResult Restore(bool forceAutomatic = false)
    {
        lock (_restoreGate)
        {
            if (_restoreCompleted)
            {
                return _lastRestore;
            }

            if (_restoreStarted)
            {
                forceAutomatic = _forceAutomatic;
            }
            else
            {
                _forceAutomatic = forceAutomatic;
            }

            _restoreStarted = true;
            if (!forceAutomatic && _changedGpus.Count == 0)
            {
                bool retainedFallback = _fallbackGpus.Count > 0;
                _lastRestore = new RestoreResult(true, !retainedFallback, retainedFallback, false, null);
                _restoreCompleted = true;
                return _lastRestore;
            }

            bool previousOk = !forceAutomatic;
            bool failed = false;
            List<string> errors = [];

            foreach (FanSnapshot snapshot in _snapshots)
            {
                if (!forceAutomatic && !_changedGpus.Contains(snapshot.GpuIndex))
                {
                    continue;
                }

                bool gpuFailed = false;
                if (!_controlRestoredGpus.Contains(snapshot.GpuIndex))
                {
                    if (!TryBuildRestoreControl(snapshot, out IReadOnlyList<CoolerControlEntry> toWrite, out string? mergeError))
                    {
                        previousOk = false;
                        gpuFailed = true;
                        if (mergeError is not null)
                        {
                            errors.Add(mergeError);
                        }
                    }
                    else if (forceAutomatic)
                    {
                        try
                        {
                            _backend.SetFanControl(snapshot.Handle, ToAuto(toWrite, snapshot));
                            _fallbackGpus.Add(snapshot.GpuIndex);
                            _controlRestoredGpus.Add(snapshot.GpuIndex);
                        }
                        catch (Exception ex)
                        {
                            gpuFailed = true;
                            errors.Add($"GPU {snapshot.GpuIndex} automatic restore failed ({ex.Message}).");
                        }
                    }
                    else
                    {
                        try
                        {
                            _backend.SetFanControl(snapshot.Handle, toWrite);
                            _fallbackGpus.Remove(snapshot.GpuIndex);
                            _controlRestoredGpus.Add(snapshot.GpuIndex);
                        }
                        catch (Exception ex)
                        {
                            previousOk = false;
                            try
                            {
                                _backend.SetFanControl(snapshot.Handle, ToAuto(toWrite, snapshot));
                                _fallbackGpus.Add(snapshot.GpuIndex);
                                _controlRestoredGpus.Add(snapshot.GpuIndex);
                            }
                            catch (Exception fallbackEx)
                            {
                                gpuFailed = true;
                                errors.Add(
                                    $"GPU {snapshot.GpuIndex} control restore failed ({ex.Message}); auto fallback failed ({fallbackEx.Message}).");
                            }
                        }
                    }
                }

                RestoreArbiters(snapshot, errors, ref gpuFailed);
                failed |= gpuFailed;
                if (!gpuFailed)
                {
                    _changedGpus.Remove(snapshot.GpuIndex);
                }
                else if (forceAutomatic)
                {
                    _changedGpus.Add(snapshot.GpuIndex);
                }
            }

            bool anyFallback = _fallbackGpus.Count > 0;
            _lastRestore = new RestoreResult(
                Attempted: true,
                PreviousPolicy: previousOk && !anyFallback && !failed,
                AutoFallback: anyFallback && !failed,
                Failed: failed,
                Error: errors.Count == 0 ? null : string.Join(" ", errors));
            _restoreCompleted = _changedGpus.Count == 0;
            return _lastRestore;
        }
    }

    public void Dispose()
    {
        _ = Restore();
    }

    private bool TryBuildRestoreControl(
        FanSnapshot snapshot,
        out IReadOnlyList<CoolerControlEntry> toWrite,
        out string? error)
    {
        IReadOnlyList<CoolerControlEntry>? live = null;
        Exception? readError = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                live = _backend.GetFanControl(snapshot.Handle);
                readError = null;
                break;
            }
            catch (Exception ex)
            {
                readError = ex;
            }
        }

        if (readError is not null || live is null)
        {
            if (snapshot.CoolerId is not null)
            {
                toWrite = [];
                error =
                    $"GPU {snapshot.GpuIndex} live control read failed; skipped restore of cooler {snapshot.CoolerId.Value} to avoid overwriting other coolers ({readError?.Message}).";
                return false;
            }

            toWrite = snapshot.Control;
            error = null;
            return true;
        }

        if (live.Count == 0)
        {
            if (snapshot.CoolerId is not null)
            {
                toWrite = [];
                error =
                    $"GPU {snapshot.GpuIndex} live control is empty; skipped restore of cooler {snapshot.CoolerId.Value} to avoid overwriting other coolers.";
                return false;
            }

            if (snapshot.Control.Count > 0)
            {
                toWrite = [];
                error =
                    $"GPU {snapshot.GpuIndex} live control is empty but cooler {snapshot.Control[0].CoolerId} was captured; skipped restore.";
                return false;
            }

            toWrite = snapshot.Control;
            error = null;
            return true;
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

        if (snapshot.CoolerId is uint requiredId
            && (!live.Any(e => e.CoolerId == requiredId) || !snapshot.Control.Any(c => c.CoolerId == requiredId)))
        {
            toWrite = [];
            error =
                $"GPU {snapshot.GpuIndex} cooler {requiredId} is missing from live or captured control; skipped restore.";
            return false;
        }

        if (snapshot.CoolerId is null)
        {
            CoolerControlEntry? missing = snapshot.Control.FirstOrDefault(
                captured => live.All(entry => entry.CoolerId != captured.CoolerId));
            if (missing is not null)
            {
                toWrite = [];
                error =
                    $"GPU {snapshot.GpuIndex} cooler {missing.CoolerId} is missing from live control; skipped restore.";
                return false;
            }
        }

        toWrite = merged;
        error = null;
        return true;
    }

    private void RestoreArbiters(FanSnapshot snapshot, List<string> errors, ref bool failed)
    {
        if (!snapshot.RestoreArbiters || snapshot.Arbiters is null)
        {
            return;
        }

        IReadOnlyList<ArbiterControlEntry> toWrite;
        try
        {
            IReadOnlyList<ArbiterControlEntry>? live = _backend.GetFanArbitersControl(snapshot.Handle);
            if (snapshot.CoolerId is uint coolerId)
            {
                if (live is null || live.Count == 0)
                {
                    failed = true;
                    errors.Add(
                        $"GPU {snapshot.GpuIndex} live Fan Stop read failed; skipped arbiter restore of cooler {coolerId} to avoid overwriting other fans.");
                    return;
                }

                if (!live.Any(e => e.Index == coolerId) || !snapshot.Arbiters.Any(a => a.Index == coolerId))
                {
                    failed = true;
                    errors.Add(
                        $"GPU {snapshot.GpuIndex} Fan Stop cooler {coolerId} is missing from live or captured arbiters; skipped arbiter restore.");
                    return;
                }

                toWrite = live
                    .Select(entry =>
                    {
                        if (entry.Index != coolerId)
                        {
                            return entry;
                        }

                        ArbiterControlEntry? snap = snapshot.Arbiters.FirstOrDefault(a => a.Index == entry.Index);
                        return snap ?? entry;
                    })
                    .ToArray();
            }
            else
            {
                toWrite = snapshot.Arbiters;
            }
        }
        catch (Exception ex)
        {
            if (snapshot.CoolerId is not null)
            {
                failed = true;
                errors.Add(
                    $"GPU {snapshot.GpuIndex} live Fan Stop read failed; skipped arbiter restore of cooler {snapshot.CoolerId.Value} to avoid overwriting other fans ({ex.Message}).");
                return;
            }

            toWrite = snapshot.Arbiters;
        }

        try
        {
            _backend.SetFanArbitersControl(snapshot.Handle, toWrite);
        }
        catch (Exception ex)
        {
            failed = true;
            errors.Add($"GPU {snapshot.GpuIndex} Fan Stop restore failed ({ex.Message}).");
        }
    }

    private static IReadOnlyList<CoolerControlEntry> ToAuto(
        IReadOnlyList<CoolerControlEntry> entries,
        FanSnapshot snapshot)
    {
        return entries
            .Select(entry =>
            {
                bool inScope = snapshot.CoolerId is not uint id || entry.CoolerId == id;
                bool captured = snapshot.Control.Any(capturedEntry => capturedEntry.CoolerId == entry.CoolerId);
                return inScope && captured
                    ? entry with { Mode = FanControlMode.Auto, Level = 0 }
                    : entry;
            })
            .ToArray();
    }
}
