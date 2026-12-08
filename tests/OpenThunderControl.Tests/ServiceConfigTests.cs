using System.Text.Json;

using OpenThunderControl.Models;
using OpenThunderControl.Services;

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
        Assert.False(config.AllowThunderMaster);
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
    public void AllowThunderMasterRoundTripsAndDefaultsOffWhenOmitted()
    {
        ServiceConfig enabled = ServiceConfig.Default() with { AllowThunderMaster = true };
        string json = JsonSerializer.Serialize(enabled, OtcJsonContext.Default.ServiceConfig);
        Assert.Contains("\"allowThunderMaster\": true", json, StringComparison.Ordinal);
        ServiceConfig restored = JsonSerializer.Deserialize(json, OtcJsonContext.Default.ServiceConfig)!;
        Assert.Equal(enabled, restored);

        const string omitted = """
            {
              "intervalSeconds": 2,
              "fanStop": false,
              "startupRetrySeconds": 60,
              "curve": {
                "minDuty": 35,
                "maxDuty": 100,
                "rampStartC": 45,
                "rampEndC": 80,
                "hysteresisC": 2,
                "emergencyC": 83
              }
            }
            """;
        ServiceConfig config = JsonSerializer.Deserialize(omitted, OtcJsonContext.Default.ServiceConfig)!;
        Assert.False(config.AllowThunderMaster);
        Assert.Equal(35, config.Curve.MinDuty);
    }

    [Fact]
    public void MissingFileLoadsTheDefaultProfile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"otc-missing-{Guid.NewGuid():N}.json");
        ServiceConfig config = ServiceConfig.Load(path);
        Assert.Equal(ServiceConfig.Default(), config);
    }

    [Fact]
    public void LoadRunsTheTrustCheckOnlyAfterTheFileExists()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"otc-missing-{Guid.NewGuid():N}.json");
        int checks = 0;
        Assert.Equal(ServiceConfig.Default(), ServiceConfig.Load(missing, () => checks++));
        Assert.Equal(0, checks);

        string path = Path.Combine(Path.GetTempPath(), $"otc-trust-{Guid.NewGuid():N}.json");
        try
        {
            ServiceConfig.Save(path, ServiceConfig.Default());
            ServiceConfig loaded = ServiceConfig.Load(path, () => checks++);
            Assert.Equal(1, checks);
            Assert.Equal(ServiceConfig.Default(), loaded);
            Assert.Throws<InvalidOperationException>(() =>
                ServiceConfig.Load(path, () => throw new InvalidOperationException("untrusted")));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AnUnconfirmedStopReportsFailure()
    {
        Assert.Equal(0u, FanRestorePending.StopExitCode(0, markerConfirmed: true));
        Assert.Equal(1u, FanRestorePending.StopExitCode(0, markerConfirmed: false));
        Assert.Equal(2u, FanRestorePending.StopExitCode(2, markerConfirmed: false));
    }
}
