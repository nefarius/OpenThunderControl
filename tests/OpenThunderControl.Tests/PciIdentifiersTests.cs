using OpenThunderControl.Models;

namespace OpenThunderControl.Tests;

public sealed class PciIdentifiersTests
{
    [Fact]
    public void VendorDeviceFormatsLow16AsVendorThenHigh16AsDevice()
    {
        PciIdentifiers ids = new(0x2204_10DE, 0x1569F278, 0xA1, 0x2204);
        Assert.Equal("10DE:2204", ids.VendorDevice);
    }
}
