namespace OpenThunderControl.Models;

public sealed record PciIdentifiers(uint DeviceId, uint SubSystemId, uint RevisionId, uint ExtDeviceId)
{
    public string VendorDevice => $"{DeviceId >> 16:X4}:{DeviceId & 0xFFFF:X4}";
}
