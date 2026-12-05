using OpenThunderControl.Models;
using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class FanControlRunnerTests
{
    [Fact]
    public void StartupRetriesUntilNvApiIsReady()
    {
        int created = 0;
        int waits = 0;
        FakeNvApiBackend backend = new();
        FanControlRunner runner = new(
            () =>
            {
                created++;
                if (created < 3)
                {
                    throw new NvApiException("nvlddmkm is not ready.");
                }

                return new NvFanController(backend);
            },
            wait: (_, _) => ++waits >= 3);

        runner.Run(ServiceConfig.Default() with { StartupRetrySeconds = 30 }, CancellationToken.None);
        Assert.Equal(3, created);
    }

    [Fact]
    public void StartupGivesUpWhenTheRetryWindowIsClosed()
    {
        FanControlRunner runner = new(() => throw new NvApiException("nvlddmkm is not ready."));
        NvApiException ex = Assert.Throws<NvApiException>(() =>
            runner.Run(ServiceConfig.Default() with { StartupRetrySeconds = 0 }, CancellationToken.None));
        Assert.Contains("nvlddmkm", ex.Message);
    }

    [Fact]
    public void WritesDutyOnlyWhenItChangesAndRestoresAutoAtZero()
    {
        FakeNvApiBackend backend = new();
        List<int> callsAtWait = [];
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, _) =>
            {
                callsAtWait.Add(backend.SetControlCalls);
                return callsAtWait.Count >= 2;
            });
        runner.Run(ServiceConfig.Default(), CancellationToken.None);

        Assert.Equal([1, 1], callsAtWait);
        Assert.Equal(2, backend.SetControlCalls);
        Assert.All(backendStatus(backend), fan =>
        {
            Assert.Equal(FanControlMode.Auto, fan.Mode);
            Assert.Equal(0u, fan.TargetPercent);
            Assert.Equal(0u, fan.DutyPercent);
        });
    }

    [Fact]
    public void FanStopIsAppliedAndRestored()
    {
        FakeNvApiBackend backend = new();
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, _) =>
            {
                Assert.NotNull(backend.Arbiters);
                Assert.All(backend.Arbiters, entry => Assert.False(entry.FanStopEnabled));
                return true;
            });
        runner.Run(ServiceConfig.Default() with { FanStop = false }, CancellationToken.None);
        Assert.NotNull(backend.Arbiters);
        Assert.All(backend.Arbiters, entry => Assert.True(entry.FanStopEnabled));
    }

    [Fact]
    public void TransientTemperatureFailureIsRetried()
    {
        FakeNvApiBackend backend = new() { FailTemperatureReads = 1 };
        List<int> callsAtWait = [];
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, _) =>
            {
                callsAtWait.Add(backend.SetControlCalls);
                return callsAtWait.Count >= 2;
            });
        runner.Run(ServiceConfig.Default() with { FanStop = null }, CancellationToken.None);
        Assert.Equal([0, 1], callsAtWait);
        Assert.Equal(2, backend.SetControlCalls);
        Assert.Equal(0, backend.FailTemperatureReads);
    }

    private static IReadOnlyList<FanChannelState> backendStatus(FakeNvApiBackend backend)
    {
        using NvFanController controller = new(backend);
        return controller.Status().Gpus.Single().Fans;
    }
}
