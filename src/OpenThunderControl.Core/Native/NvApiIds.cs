namespace OpenThunderControl.Native;

internal static class NvApiIds
{
    public const uint Initialize = 0x0150E828;
    public const uint Unload = 0xD22BDD7E;
    public const uint EnumPhysicalGpus = 0xE5AC921F;
    public const uint GpuGetFullName = 0xCEEE8E9F;
    public const uint GpuGetPciIdentifiers = 0x2DDFB66E;
    public const uint GpuGetThermalSettings = 0xE3640A56;
    public const uint ClientFanCoolersGetInfo = 0xFB85B01E;
    public const uint ClientFanCoolersGetStatus = 0x35AED5E8;
    public const uint ClientFanCoolersGetControl = 0x814B209F;
    public const uint ClientFanCoolersSetControl = 0xA58971A5;
    public const uint ClientFanArbitersGetInfo = 0xDDDFDA38;
    public const uint ClientFanArbitersGetControl = 0x600F612E;
    public const uint ClientFanArbitersSetControl = 0x44CD3014;
    public const uint ClientFanPoliciesGetInfo = 0x52B76D12;
    public const uint ClientFanPoliciesGetControl = 0xE543C540;
    public const uint ClientFanPoliciesSetControl = 0xC181947A;
}
