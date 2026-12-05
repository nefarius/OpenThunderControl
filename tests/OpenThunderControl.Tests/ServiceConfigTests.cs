using System.Text.Json;

using OpenThunderControl.Models;

namespace OpenThunderControl.Tests;

public sealed class ServiceConfigTests
{
    [Fact]
    public void DefaultProfileIsTheBalancedFloor()
    {
        ServiceConfig config = ServiceConfig.Default();
        Assert.Equal(35, config.Curve.MinDuty);
        Assert.Equal(100, config.Curve.MaxDuty);
        Assert.Equal(45, config.Curve.RampStartC);
        Assert.Equal(80, config.Curve.RampEndC);
        Assert.Equal(2, config.Curve.HysteresisC);
        Assert.Equal(83, config.Curve.EmergencyC);
        Assert.False(config.FanStop);
        Assert.Equal(2, config.IntervalSeconds);
        Assert.Equal(60, config.StartupRetrySeconds);
    }

    [Fact]
    public void JsonRoundTripPreservesTheDefaultProfile()
    {
        ServiceConfig config = ServiceConfig.Default();
        string json = JsonSerializer.Serialize(config, OtcJsonContext.Default.ServiceConfig);
        ServiceConfig restored = JsonSerializer.Deserialize(json, OtcJsonContext.Default.ServiceConfig)!;
        Assert.Equal(config, restored);
    }

    [Fact]
    public void MissingFileLoadsTheDefaultProfile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"otc-missing-{Guid.NewGuid():N}.json");
        ServiceConfig config = ServiceConfig.Load(path);
        Assert.Equal(ServiceConfig.Default(), config);
    }
}
