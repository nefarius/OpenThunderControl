using System.Runtime.InteropServices;

#pragma warning disable CS0649 // Native NVAPI fills these structs by pointer.

namespace OpenThunderControl.Native;

internal static class NvApiLimits
{
    public const int MaxPhysicalGpus = 64;
    public const int MaxFanCoolers = 32;
    public const int MaxFanArbiters = 32;
    public const int ShortString = 64;
    public const int MaxThermalSensors = 3;
    public const int ThermalTargetAll = 15;
}

[StructLayout(LayoutKind.Explicit, Size = Size)]
internal unsafe struct NvFanCoolersInfo
{
    public const int Size = 0x62C;
    public const uint Version1 = Size | (1u << 16);
    public const int HeaderSize = 0x2C;
    public const int EntrySize = 0x30;

    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint Unknown;
    [FieldOffset(8)] public uint Count;
    [FieldOffset(HeaderSize)] private fixed byte _entries[EntrySize * NvApiLimits.MaxFanCoolers];

    public ref NvFanCoolersInfoEntry Entry(int index)
    {
        fixed (byte* p = _entries)
        {
            return ref ((NvFanCoolersInfoEntry*)p)[index];
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = NvFanCoolersInfo.EntrySize)]
internal struct NvFanCoolersInfoEntry
{
    [FieldOffset(0)] public uint CoolerId;
    [FieldOffset(4)] public uint Unknown1;
    [FieldOffset(8)] public uint Unknown2;
    [FieldOffset(12)] public uint MaximumRpm;
}

[StructLayout(LayoutKind.Explicit, Size = Size)]
internal unsafe struct NvFanCoolersStatus
{
    public const int Size = 0x6A8;
    public const uint Version1 = Size | (1u << 16);
    public const int HeaderSize = 0x28;
    public const int EntrySize = 0x34;

    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint Count;
    [FieldOffset(HeaderSize)] private fixed byte _entries[EntrySize * NvApiLimits.MaxFanCoolers];

    public ref NvFanCoolersStatusEntry Entry(int index)
    {
        fixed (byte* p = _entries)
        {
            return ref ((NvFanCoolersStatusEntry*)p)[index];
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = NvFanCoolersStatus.EntrySize)]
internal struct NvFanCoolersStatusEntry
{
    [FieldOffset(0)] public uint CoolerId;
    [FieldOffset(4)] public uint CurrentRpm;
    [FieldOffset(8)] public uint CurrentMinLevel;
    [FieldOffset(12)] public uint CurrentMaxLevel;
    [FieldOffset(16)] public uint CurrentLevel;
}

[StructLayout(LayoutKind.Explicit, Size = Size)]
internal unsafe struct NvFanCoolersControl
{
    public const int Size = 0x5AC;
    public const uint Version1 = Size | (1u << 16);
    public const int HeaderSize = 0x2C;
    public const int EntrySize = 0x2C;

    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public uint Reserved;
    [FieldOffset(8)] public uint Count;
    [FieldOffset(HeaderSize)] private fixed byte _entries[EntrySize * NvApiLimits.MaxFanCoolers];

    public ref NvFanCoolersControlEntry Entry(int index)
    {
        fixed (byte* p = _entries)
        {
            return ref ((NvFanCoolersControlEntry*)p)[index];
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = NvFanCoolersControl.EntrySize)]
internal struct NvFanCoolersControlEntry
{
    [FieldOffset(0)] public uint CoolerId;
    [FieldOffset(4)] public uint Level;
    [FieldOffset(8)] public uint ControlMode;
}

[StructLayout(LayoutKind.Explicit, Size = Size)]
internal unsafe struct NvFanArbitersInfo
{
    public const int Size = 0x524;
    public const uint Version1 = Size | (1u << 16);
    public const int HeaderSize = 0x24;
    public const int EntrySize = 0x28;

    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public byte Count;
    [FieldOffset(HeaderSize)] private fixed byte _entries[EntrySize * NvApiLimits.MaxFanArbiters];

    public ref NvFanArbitersInfoEntry Entry(int index)
    {
        fixed (byte* p = _entries)
        {
            return ref ((NvFanArbitersInfoEntry*)p)[index];
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = NvFanArbitersInfo.EntrySize)]
internal struct NvFanArbitersInfoEntry
{
    [FieldOffset(0)] public uint Flags;
    [FieldOffset(4)] public byte Index;
}

[StructLayout(LayoutKind.Explicit, Size = Size)]
internal unsafe struct NvFanArbitersControl
{
    public const int Size = 0x124;
    public const uint Version1 = Size | (1u << 16);
    public const int HeaderSize = 0x24;
    public const int EntrySize = 8;

    [FieldOffset(0)] public uint Version;
    [FieldOffset(4)] public byte Count;
    [FieldOffset(HeaderSize)] private fixed byte _entries[EntrySize * NvApiLimits.MaxFanArbiters];

    public ref NvFanArbitersControlEntry Entry(int index)
    {
        fixed (byte* p = _entries)
        {
            return ref ((NvFanArbitersControlEntry*)p)[index];
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = NvFanArbitersControl.EntrySize)]
internal struct NvFanArbitersControlEntry
{
    [FieldOffset(0)] public byte Index;
    [FieldOffset(4)] public uint Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NvThermalSensor
{
    public int Controller;
    public int DefaultMinTemp;
    public int DefaultMaxTemp;
    public int CurrentTemp;
    public int Target;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NvThermalSettings
{
    public const int Size = 8 + (20 * NvApiLimits.MaxThermalSensors);
    public const uint Version2 = Size | (2u << 16);

    public uint Version;
    public uint Count;
    public NvThermalSensor Sensor0;
    public NvThermalSensor Sensor1;
    public NvThermalSensor Sensor2;
}
