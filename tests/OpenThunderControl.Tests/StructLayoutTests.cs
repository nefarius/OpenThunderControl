using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using OpenThunderControl.Native;

namespace OpenThunderControl.Tests;

public sealed class StructLayoutTests
{
    [Fact]
    public unsafe void FanCoolerStructSizesMatchThunderMaster()
    {
        Assert.Equal(0x62C, sizeof(NvFanCoolersInfo));
        Assert.Equal(0x62C, NvFanCoolersInfo.Size);
        Assert.Equal(0x30, sizeof(NvFanCoolersInfoEntry));
        Assert.Equal(0x2C, NvFanCoolersInfo.HeaderSize);

        Assert.Equal(0x6A8, sizeof(NvFanCoolersStatus));
        Assert.Equal(0x34, sizeof(NvFanCoolersStatusEntry));
        Assert.Equal(0x28, NvFanCoolersStatus.HeaderSize);

        Assert.Equal(0x5AC, sizeof(NvFanCoolersControl));
        Assert.Equal(0x2C, sizeof(NvFanCoolersControlEntry));
        Assert.Equal(0x2C, NvFanCoolersControl.HeaderSize);

        Assert.Equal(0x524, sizeof(NvFanArbitersInfo));
        Assert.Equal(0x28, sizeof(NvFanArbitersInfoEntry));
        Assert.Equal(0x124, sizeof(NvFanArbitersControl));
        Assert.Equal(8, sizeof(NvFanArbitersControlEntry));
        Assert.Equal(20, sizeof(NvThermalSensor));
        Assert.Equal(NvThermalSettings.Size, sizeof(NvThermalSettings));
    }

    [Fact]
    public void VersionWordsUseSizeInLowWord()
    {
        Assert.Equal(0x0001062Cu, NvFanCoolersInfo.Version1);
        Assert.Equal(0x000106A8u, NvFanCoolersStatus.Version1);
        Assert.Equal(0x000105ACu, NvFanCoolersControl.Version1);
        Assert.Equal(0x00010524u, NvFanArbitersInfo.Version1);
        Assert.Equal(0x00010124u, NvFanArbitersControl.Version1);
        Assert.Equal(0x00020044u, NvThermalSettings.Version2);
    }

    [Fact]
    public void FanControlEntryOffsetsMatchThunderMaster()
    {
        Assert.Equal(0, Marshal.OffsetOf<NvFanCoolersControlEntry>(nameof(NvFanCoolersControlEntry.CoolerId)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<NvFanCoolersControlEntry>(nameof(NvFanCoolersControlEntry.Level)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<NvFanCoolersControlEntry>(nameof(NvFanCoolersControlEntry.ControlMode)).ToInt32());
        Assert.Equal(0, Marshal.OffsetOf<NvFanCoolersStatusEntry>(nameof(NvFanCoolersStatusEntry.CoolerId)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<NvFanCoolersStatusEntry>(nameof(NvFanCoolersStatusEntry.CurrentRpm)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<NvFanCoolersStatusEntry>(nameof(NvFanCoolersStatusEntry.CurrentMinLevel)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<NvFanCoolersStatusEntry>(nameof(NvFanCoolersStatusEntry.CurrentMaxLevel)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<NvFanCoolersStatusEntry>(nameof(NvFanCoolersStatusEntry.CurrentLevel)).ToInt32());
        Assert.Equal(0, Marshal.OffsetOf<NvFanArbitersControl>(nameof(NvFanArbitersControl.Version)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<NvFanArbitersControl>(nameof(NvFanArbitersControl.Count)).ToInt32());
        Assert.Equal(0, Marshal.OffsetOf<NvFanArbitersControlEntry>(nameof(NvFanArbitersControlEntry.Index)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<NvFanArbitersControlEntry>(nameof(NvFanArbitersControlEntry.Flags)).ToInt32());
    }

    [Fact]
    public void EntryArraysFitInsideDeclaredStructSize()
    {
        Assert.Equal(
            NvFanCoolersControl.HeaderSize + (NvFanCoolersControl.EntrySize * NvApiLimits.MaxFanCoolers),
            NvFanCoolersControl.Size);
        Assert.Equal(
            NvFanCoolersStatus.HeaderSize + (NvFanCoolersStatus.EntrySize * NvApiLimits.MaxFanCoolers),
            NvFanCoolersStatus.Size);
        Assert.Equal(
            NvFanCoolersInfo.HeaderSize + (NvFanCoolersInfo.EntrySize * NvApiLimits.MaxFanCoolers),
            NvFanCoolersInfo.Size);
        Assert.Equal(
            NvFanArbitersControl.HeaderSize + (NvFanArbitersControl.EntrySize * NvApiLimits.MaxFanArbiters),
            NvFanArbitersControl.Size);
        Assert.Equal(
            NvFanArbitersInfo.HeaderSize + (NvFanArbitersInfo.EntrySize * NvApiLimits.MaxFanArbiters),
            NvFanArbitersInfo.Size);
        Assert.True(Unsafe.SizeOf<NvFanCoolersControl>() >= NvFanCoolersControl.Size);
    }
}
