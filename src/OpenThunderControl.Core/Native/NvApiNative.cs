using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

using OpenThunderControl.Models;
using OpenThunderControl.Services;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.LibraryLoader;

namespace OpenThunderControl.Native;

[SupportedOSPlatform("windows5.1.2600")]
internal sealed unsafe class NvApiNative : INvApiBackend
{
    private readonly HMODULE _module;
    private readonly delegate* unmanaged[Cdecl]<NvApiStatus> _unload;
    private readonly delegate* unmanaged[Cdecl]<nint*, int*, NvApiStatus> _enumPhysicalGpus;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, NvApiStatus> _getFullName;
    private readonly delegate* unmanaged[Cdecl]<nint, uint*, uint*, uint*, uint*, NvApiStatus> _getPci;
    private readonly delegate* unmanaged[Cdecl]<nint, int, NvThermalSettings*, NvApiStatus> _getThermal;
    private readonly delegate* unmanaged[Cdecl]<nint, NvFanCoolersInfo*, NvApiStatus> _getFanInfo;
    private readonly delegate* unmanaged[Cdecl]<nint, NvFanCoolersStatus*, NvApiStatus> _getFanStatus;
    private readonly delegate* unmanaged[Cdecl]<nint, NvFanCoolersControl*, NvApiStatus> _getFanControl;
    private readonly delegate* unmanaged[Cdecl]<nint, NvFanCoolersControl*, NvApiStatus> _setFanControl;
    private readonly delegate* unmanaged[Cdecl]<nint, NvFanArbitersControl*, NvApiStatus> _getFanArbitersControl;
    private readonly delegate* unmanaged[Cdecl]<nint, NvFanArbitersControl*, NvApiStatus> _setFanArbitersControl;
    private bool _disposed;

    private NvApiNative(
        HMODULE module,
        delegate* unmanaged[Cdecl]<NvApiStatus> unload,
        delegate* unmanaged[Cdecl]<nint*, int*, NvApiStatus> enumPhysicalGpus,
        delegate* unmanaged[Cdecl]<nint, byte*, NvApiStatus> getFullName,
        delegate* unmanaged[Cdecl]<nint, uint*, uint*, uint*, uint*, NvApiStatus> getPci,
        delegate* unmanaged[Cdecl]<nint, int, NvThermalSettings*, NvApiStatus> getThermal,
        delegate* unmanaged[Cdecl]<nint, NvFanCoolersInfo*, NvApiStatus> getFanInfo,
        delegate* unmanaged[Cdecl]<nint, NvFanCoolersStatus*, NvApiStatus> getFanStatus,
        delegate* unmanaged[Cdecl]<nint, NvFanCoolersControl*, NvApiStatus> getFanControl,
        delegate* unmanaged[Cdecl]<nint, NvFanCoolersControl*, NvApiStatus> setFanControl,
        delegate* unmanaged[Cdecl]<nint, NvFanArbitersControl*, NvApiStatus> getFanArbitersControl,
        delegate* unmanaged[Cdecl]<nint, NvFanArbitersControl*, NvApiStatus> setFanArbitersControl)
    {
        _module = module;
        _unload = unload;
        _enumPhysicalGpus = enumPhysicalGpus;
        _getFullName = getFullName;
        _getPci = getPci;
        _getThermal = getThermal;
        _getFanInfo = getFanInfo;
        _getFanStatus = getFanStatus;
        _getFanControl = getFanControl;
        _setFanControl = setFanControl;
        _getFanArbitersControl = getFanArbitersControl;
        _setFanArbitersControl = setFanArbitersControl;
    }

    public static NvApiNative Create()
    {
        HMODULE module;
        fixed (char* libraryName = "nvapi64.dll")
        {
            module = PInvoke.LoadLibraryEx(
                libraryName,
                HANDLE.Null,
                LOAD_LIBRARY_FLAGS.LOAD_LIBRARY_SEARCH_SYSTEM32);
        }

        if (module.IsNull)
        {
            throw new NvApiException("nvapi64.dll was not found in System32. Install an NVIDIA display driver.");
        }

        try
        {
            delegate* unmanaged[Cdecl]<uint, nint> query = (delegate* unmanaged[Cdecl]<uint, nint>)GetExport(module, "nvapi_QueryInterface");
            if (query == null)
            {
                throw new NvApiException("nvapi_QueryInterface was not exported by nvapi64.dll.");
            }

            delegate* unmanaged[Cdecl]<NvApiStatus> initialize = (delegate* unmanaged[Cdecl]<NvApiStatus>)query(NvApiIds.Initialize);
            Check(initialize == null ? NvApiStatus.FunctionNotFound : initialize(), "NvAPI_Initialize");

            return new NvApiNative(
                module,
                (delegate* unmanaged[Cdecl]<NvApiStatus>)query(NvApiIds.Unload),
                (delegate* unmanaged[Cdecl]<nint*, int*, NvApiStatus>)query(NvApiIds.EnumPhysicalGpus),
                (delegate* unmanaged[Cdecl]<nint, byte*, NvApiStatus>)query(NvApiIds.GpuGetFullName),
                (delegate* unmanaged[Cdecl]<nint, uint*, uint*, uint*, uint*, NvApiStatus>)query(NvApiIds.GpuGetPciIdentifiers),
                (delegate* unmanaged[Cdecl]<nint, int, NvThermalSettings*, NvApiStatus>)query(NvApiIds.GpuGetThermalSettings),
                (delegate* unmanaged[Cdecl]<nint, NvFanCoolersInfo*, NvApiStatus>)query(NvApiIds.ClientFanCoolersGetInfo),
                (delegate* unmanaged[Cdecl]<nint, NvFanCoolersStatus*, NvApiStatus>)query(NvApiIds.ClientFanCoolersGetStatus),
                (delegate* unmanaged[Cdecl]<nint, NvFanCoolersControl*, NvApiStatus>)query(NvApiIds.ClientFanCoolersGetControl),
                (delegate* unmanaged[Cdecl]<nint, NvFanCoolersControl*, NvApiStatus>)query(NvApiIds.ClientFanCoolersSetControl),
                (delegate* unmanaged[Cdecl]<nint, NvFanArbitersControl*, NvApiStatus>)query(NvApiIds.ClientFanArbitersGetControl),
                (delegate* unmanaged[Cdecl]<nint, NvFanArbitersControl*, NvApiStatus>)query(NvApiIds.ClientFanArbitersSetControl));
        }
        catch
        {
            _ = PInvoke.FreeLibrary(module);
            throw;
        }
    }

    public IReadOnlyList<GpuHandleInfo> EnumerateGpus()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_enumPhysicalGpus == null)
        {
            throw new NvApiException("NvAPI_EnumPhysicalGPUs is not available.");
        }

        nint* handles = stackalloc nint[NvApiLimits.MaxPhysicalGpus];
        int count = 0;
        Check(_enumPhysicalGpus(handles, &count), "NvAPI_EnumPhysicalGPUs");

        GpuHandleInfo[] result = new GpuHandleInfo[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = new GpuHandleInfo(i, handles[i]);
        }

        return result;
    }

    public string GetFullName(nint gpu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_getFullName == null)
        {
            throw new NvApiException("NvAPI_GPU_GetFullName is not available.");
        }

        byte* buffer = stackalloc byte[NvApiLimits.ShortString];
        Check(_getFullName(gpu, buffer), "NvAPI_GPU_GetFullName");
        int length = 0;
        while (length < NvApiLimits.ShortString && buffer[length] != 0)
        {
            length++;
        }

        return Encoding.ASCII.GetString(new ReadOnlySpan<byte>(buffer, length));
    }

    public PciIdentifiers GetPciIds(nint gpu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_getPci == null)
        {
            throw new NvApiException("NvAPI_GPU_GetPCIIdentifiers is not available.");
        }

        uint deviceId = 0, subSystemId = 0, revisionId = 0, extDeviceId = 0;
        Check(_getPci(gpu, &deviceId, &subSystemId, &revisionId, &extDeviceId), "NvAPI_GPU_GetPCIIdentifiers");
        return new PciIdentifiers(deviceId, subSystemId, revisionId, extDeviceId);
    }

    public int? GetGpuTemperatureC(nint gpu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_getThermal == null)
        {
            return null;
        }

        NvThermalSettings settings = default;
        settings.Version = NvThermalSettings.Version2;
        NvApiStatus status = _getThermal(gpu, NvApiLimits.ThermalTargetAll, &settings);
        if (status != NvApiStatus.Ok || settings.Count == 0)
        {
            return null;
        }

        return settings.Sensor0.CurrentTemp;
    }

    public IReadOnlyList<CoolerInfoEntry> GetFanInfo(nint gpu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_getFanInfo == null)
        {
            throw new NvApiException("NvAPI_GPU_ClientFanCoolersGetInfo is not available.");
        }

        NvFanCoolersInfo info = default;
        info.Version = NvFanCoolersInfo.Version1;
        Check(_getFanInfo(gpu, &info), "NvAPI_GPU_ClientFanCoolersGetInfo");

        int count = ClampCount(info.Count, NvApiLimits.MaxFanCoolers);
        CoolerInfoEntry[] result = new CoolerInfoEntry[count];
        for (int i = 0; i < count; i++)
        {
            ref NvFanCoolersInfoEntry entry = ref info.Entry(i);
            result[i] = new CoolerInfoEntry(entry.CoolerId, entry.MaximumRpm);
        }

        return result;
    }

    public IReadOnlyList<CoolerStatusEntry> GetFanStatus(nint gpu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_getFanStatus == null)
        {
            throw new NvApiException("NvAPI_GPU_ClientFanCoolersGetStatus is not available.");
        }

        NvFanCoolersStatus status = default;
        status.Version = NvFanCoolersStatus.Version1;
        Check(_getFanStatus(gpu, &status), "NvAPI_GPU_ClientFanCoolersGetStatus");

        int count = ClampCount(status.Count, NvApiLimits.MaxFanCoolers);
        CoolerStatusEntry[] result = new CoolerStatusEntry[count];
        for (int i = 0; i < count; i++)
        {
            ref NvFanCoolersStatusEntry entry = ref status.Entry(i);
            result[i] = new CoolerStatusEntry(
                entry.CoolerId,
                entry.CurrentRpm,
                entry.CurrentMinLevel,
                entry.CurrentMaxLevel,
                entry.CurrentLevel);
        }

        return result;
    }

    public IReadOnlyList<CoolerControlEntry> GetFanControl(nint gpu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_getFanControl == null)
        {
            throw new NvApiException("NvAPI_GPU_ClientFanCoolersGetControl is not available.");
        }

        NvFanCoolersControl control = default;
        control.Version = NvFanCoolersControl.Version1;
        Check(_getFanControl(gpu, &control), "NvAPI_GPU_ClientFanCoolersGetControl");

        int count = ClampCount(control.Count, NvApiLimits.MaxFanCoolers);
        CoolerControlEntry[] result = new CoolerControlEntry[count];
        for (int i = 0; i < count; i++)
        {
            ref NvFanCoolersControlEntry entry = ref control.Entry(i);
            result[i] = new CoolerControlEntry(
                entry.CoolerId,
                entry.Level,
                entry.ControlMode == 1 ? FanControlMode.Manual : FanControlMode.Auto);
        }

        return result;
    }

    public void SetFanControl(nint gpu, IReadOnlyList<CoolerControlEntry> entries)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_setFanControl == null)
        {
            throw new NvApiException("NvAPI_GPU_ClientFanCoolersSetControl is not available.");
        }

        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > NvApiLimits.MaxFanCoolers)
        {
            throw new NvApiException($"At most {NvApiLimits.MaxFanCoolers} coolers can be programmed.");
        }

        NvFanCoolersControl control = default;
        control.Version = NvFanCoolersControl.Version1;
        control.Count = (uint)entries.Count;
        for (int i = 0; i < entries.Count; i++)
        {
            CoolerControlEntry source = entries[i];
            ref NvFanCoolersControlEntry dest = ref control.Entry(i);
            dest.CoolerId = source.CoolerId;
            dest.Level = source.Level;
            dest.ControlMode = (uint)source.Mode;
        }

        Check(_setFanControl(gpu, &control), "NvAPI_GPU_ClientFanCoolersSetControl");
    }

    public IReadOnlyList<ArbiterControlEntry>? GetFanArbitersControl(nint gpu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_getFanArbitersControl == null)
        {
            return null;
        }

        NvFanArbitersControl control = default;
        control.Version = NvFanArbitersControl.Version1;
        NvApiStatus status = _getFanArbitersControl(gpu, &control);
        if (status is NvApiStatus.NotSupported or NvApiStatus.NoImplementation or NvApiStatus.FunctionNotFound)
        {
            return null;
        }

        Check(status, "NvAPI_GPU_ClientFanArbitersGetControl");

        int count = ClampCount(control.Count, NvApiLimits.MaxFanArbiters);
        ArbiterControlEntry[] result = new ArbiterControlEntry[count];
        for (int i = 0; i < count; i++)
        {
            ref NvFanArbitersControlEntry entry = ref control.Entry(i);
            result[i] = new ArbiterControlEntry(entry.Index, (entry.Flags & 1) != 0);
        }

        return result;
    }

    public void SetFanArbitersControl(nint gpu, IReadOnlyList<ArbiterControlEntry> entries)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_setFanArbitersControl == null)
        {
            throw new NvApiException("NvAPI_GPU_ClientFanArbitersSetControl is not available.");
        }

        ArgumentNullException.ThrowIfNull(entries);
        NvFanArbitersControl control = default;
        control.Version = NvFanArbitersControl.Version1;
        control.Count = (byte)entries.Count;
        for (int i = 0; i < entries.Count; i++)
        {
            ArbiterControlEntry source = entries[i];
            ref NvFanArbitersControlEntry dest = ref control.Entry(i);
            dest.Index = source.Index;
            dest.Flags = source.FanStopEnabled ? 1u : 0u;
        }

        Check(_setFanArbitersControl(gpu, &control), "NvAPI_GPU_ClientFanArbitersSetControl");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_unload != null)
        {
            _ = _unload();
        }

        _ = PInvoke.FreeLibrary(_module);
    }

    private static nint GetExport(HMODULE module, string name)
    {
        FARPROC proc;
        fixed (byte* p = Encoding.ASCII.GetBytes(name + "\0"))
        {
            proc = PInvoke.GetProcAddress(module, (PCSTR)p);
        }

        return proc.Value;
    }

    private static int ClampCount(uint count, int max)
    {
        return (int)Math.Min(count, (uint)max);
    }

    private static int ClampCount(byte count, int max)
    {
        return Math.Min(count, max);
    }

    private static void Check(NvApiStatus status, string api)
    {
        if (status != NvApiStatus.Ok)
        {
            throw new NvApiException($"{api} failed: {status} ({(int)status}).");
        }
    }
}
