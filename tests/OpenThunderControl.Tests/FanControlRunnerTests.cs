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
    public void AdmissionRunsAgainAfterAStartupRetryAndARefusalDoesNotOpenASession()
    {
        int created = 0;
        int admitted = 0;
        int waits = 0;
        FakeNvApiBackend backend = new();
        FanControlRunner runner = new(
            () =>
            {
                created++;
                if (created == 1)
                {
                    throw new NvApiException("nvlddmkm is not ready.");
                }

                return new NvFanController(backend);
            },
            wait: (_, _) => ++waits > 1,
            beforeSession: () => admitted++);
        runner.Run(ServiceConfig.Default() with { StartupRetrySeconds = 30, FanStop = null }, CancellationToken.None);
        Assert.Equal(2, created);
        Assert.Equal(2, admitted);

        bool opened = false;
        FanControlRunner refused = new(
            () =>
            {
                opened = true;
                throw new InvalidOperationException("session opened");
            },
            beforeSession: () => throw new NvApiException("ThunderMaster is running."));
        NvApiException ex = Assert.Throws<NvApiException>(() =>
            refused.Run(ServiceConfig.Default() with { StartupRetrySeconds = 30 }, CancellationToken.None));
        Assert.Contains("ThunderMaster", ex.Message, StringComparison.Ordinal);
        Assert.False(opened);

        int attempts = 0;
        FanControlRunner insideStartup = new(() =>
        {
            attempts++;
            throw new ThunderMasterRunningException("ThunderMaster is running.");
        });
        Assert.Throws<ThunderMasterRunningException>(() =>
            insideStartup.Run(ServiceConfig.Default() with { StartupRetrySeconds = 30 }, CancellationToken.None));
        Assert.Equal(1, attempts);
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

    [Fact]
    public void ForegroundRunRestoresTheCapturedManualPolicy()
    {
        FakeNvApiBackend backend = new();
        using (NvFanController setup = new(backend))
        {
            _ = setup.SetDuty(40);
        }

        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, _) => true);
        runner.Run(ServiceConfig.Default() with { FanStop = null }, CancellationToken.None);

        Assert.All(backendStatus(backend), fan =>
        {
            Assert.Equal(FanControlMode.Manual, fan.Mode);
            Assert.Equal(40u, fan.TargetPercent);
        });
    }

    [Fact]
    public void ServiceStopRestoresAutomaticControl()
    {
        FakeNvApiBackend backend = new();
        using (NvFanController setup = new(backend))
        {
            _ = setup.SetDuty(40);
        }

        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, _) => true);
        runner.Run(
            ServiceConfig.Default() with { FanStop = null },
            CancellationToken.None,
            restoreAutomatic: true);

        Assert.All(backendStatus(backend), fan =>
        {
            Assert.Equal(FanControlMode.Auto, fan.Mode);
            Assert.Equal(0u, fan.TargetPercent);
            Assert.Equal(0u, fan.DutyPercent);
        });
    }

    [Fact]
    public void RepeatedTemperatureFailuresRestoreInsteadOfHoldingManualDuty()
    {
        FakeNvApiBackend backend = new();
        int waits = 0;
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, _) =>
            {
                waits++;
                backend.FailTemperatureReads = 5;
                return false;
            });

        NvApiException ex = Assert.Throws<NvApiException>(() =>
            runner.Run(
                ServiceConfig.Default() with { FanStop = null, StartupRetrySeconds = 0 },
                CancellationToken.None));
        Assert.Contains("temperature", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, waits);
        Assert.Equal(2, backend.SetControlCalls);
        backend.FailTemperatureReads = 0;
        Assert.All(backendStatus(backend), fan =>
        {
            Assert.Equal(FanControlMode.Auto, fan.Mode);
            Assert.Equal(0u, fan.TargetPercent);
        });
    }

    [Fact]
    public void ServiceStopSetsAutomaticControlWhenTheDutyAlreadyMatches()
    {
        FakeNvApiBackend backend = new();
        using (NvFanController setup = new(backend))
        {
            _ = setup.SetDuty(48);
        }

        int writesBeforeRestore = 0;
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, _) =>
            {
                writesBeforeRestore = backend.SetControlCalls;
                return true;
            });
        runner.Run(
            ServiceConfig.Default() with { FanStop = null },
            CancellationToken.None,
            restoreAutomatic: true);

        Assert.Equal(1, writesBeforeRestore);
        Assert.Equal(2, backend.SetControlCalls);
        Assert.All(backendStatus(backend), fan =>
        {
            Assert.Equal(FanControlMode.Auto, fan.Mode);
            Assert.Equal(0u, fan.TargetPercent);
        });
    }

    [Fact]
    public void CancelledRestoreFailureStaysARestoreFailure()
    {
        FakeNvApiBackend backend = new();
        using (NvFanController setup = new(backend))
        {
            _ = setup.SetDuty(40);
        }

        backend.SetControlFailures.Enqueue(false);
        backend.SetControlFailures.Enqueue(true);
        using CancellationTokenSource cancel = new();
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            wait: (_, token) =>
            {
                cancel.Cancel();
                return token.IsCancellationRequested;
            });

        FanRestoreException ex = Assert.Throws<FanRestoreException>(() =>
            runner.Run(
                ServiceConfig.Default() with { FanStop = null, StartupRetrySeconds = 30 },
                cancel.Token,
                restoreAutomatic: true));
        Assert.Contains("automatic restore", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.All(backendStatus(backend), fan =>
        {
            Assert.Equal(FanControlMode.Auto, fan.Mode);
            Assert.Equal(0u, fan.TargetPercent);
        });
    }

    [Fact]
    public void UnknownCoolerFailsBeforeTheSessionCallback()
    {
        FakeNvApiBackend backend = new();
        bool called = false;
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            onSessionStarted: _ => called = true);
        NvApiException ex = Assert.Throws<NvApiException>(() =>
            runner.Run(
                ServiceConfig.Default() with { CoolerId = 99, FanStop = null, StartupRetrySeconds = 0 },
                CancellationToken.None));
        Assert.Contains("no cooler 99", ex.Message, StringComparison.Ordinal);
        Assert.False(called);
        Assert.Equal(0, backend.SetControlCalls);
    }

    [Fact]
    public void SessionCallbackSeesCapturedGpusAndAPublishFailureDoesNotForceAutomatic()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        using (NvFanController setup = new(backend))
        {
            _ = setup.SetDuty(40);
        }

        int writesAtStart = backend.SetControlCalls;
        List<int> seen = [];
        FanControlRunner runner = new(
            () => new NvFanController(backend),
            onSessionStarted: session =>
            {
                seen.AddRange(session.CapturedGpuIndexes);
                throw new IOException("marker disk full");
            });

        IOException ex = Assert.Throws<IOException>(() =>
            runner.Run(
                ServiceConfig.Default() with { FanStop = null, StartupRetrySeconds = 0 },
                CancellationToken.None,
                restoreAutomatic: true));
        Assert.Contains("marker disk full", ex.Message, StringComparison.Ordinal);
        Assert.Equal([0, 1], seen);
        Assert.Equal(writesAtStart, backend.SetControlCalls);
        using NvFanController check = new(backend);
        Assert.All(check.Status().Gpus, gpu => Assert.All(gpu.Fans, fan =>
        {
            Assert.Equal(FanControlMode.Manual, fan.Mode);
            Assert.Equal(40u, fan.TargetPercent);
        }));
    }

    private static IReadOnlyList<FanChannelState> backendStatus(FakeNvApiBackend backend)
    {
        using NvFanController controller = new(backend);
        return controller.Status().Gpus.Single().Fans;
    }
}
