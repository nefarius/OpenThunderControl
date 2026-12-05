using OpenThunderControl.Models;
using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class FanControllerTests
{
    [Fact]
    public void StatusReportsBothCoolers()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        StatusReport report = controller.Status();
        GpuSummary gpu = Assert.Single(report.Gpus);
        Assert.Equal("NVIDIA GeForce RTX 3090", gpu.Name);
        Assert.Equal("10DE:2204", gpu.Pci.VendorDevice);
        Assert.Equal(52, gpu.TemperatureC);
        Assert.Equal(2, gpu.Fans.Count);
        Assert.All(gpu.Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
        Assert.All(gpu.Fans, fan => Assert.True(fan.FanStopEnabled));
    }

    [Fact]
    public void SessionCapturesThePciIdentityOfEachGpu()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        using FanControlSession session = controller.BeginSession();
        CapturedGpu captured = Assert.Single(session.CapturedGpus);
        Assert.Equal(0, captured.Index);
        Assert.Equal(new PciIdentifiers(0x220410DE, 0x1569F278, 0xA1, 0x2204), captured.Pci);
    }

    [Fact]
    public void ConfirmationInventorySkipsAnUnrelatedGpuWhoseFanReadFails()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        PciIdentifiers first = new(0x220410DE, 0x11111111, 0xA1, 0x2204);
        PciIdentifiers second = new(0x220410DE, 0x22222222, 0xA1, 0x2204);
        backend.SetPci(0, first);
        backend.SetPci(1, second);
        backend.FailFanControlHandle = 2;
        using NvFanController controller = new(backend);
        PendingTarget target = new(0, null, first);
        IReadOnlyList<GpuSummary> inventory = controller.ReadConfirmationInventory([target]);
        Assert.Equal(2, inventory.Count);
        GpuSummary gpu = Assert.Single(inventory, item => item.Fans.Count > 0);
        Assert.Equal(0, gpu.Index);
        Assert.Equal(first, gpu.Pci);
        Assert.True(FanRestorePending.AllCapturedFansAreAutomatic([target], inventory));
    }

    [Fact]
    public void LegacyConfirmationCountsEveryEnumeratedGpu()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        backend.SetPci(0, new PciIdentifiers(0x220410DE, 0x11111111, 0xA1, 0x2204));
        backend.SetPci(1, new PciIdentifiers(0x220410DE, 0x22222222, 0xA1, 0x2204));
        backend.FailFanControlHandle = 2;
        using NvFanController controller = new(backend);
        PendingTarget legacy = new(0, null);
        IReadOnlyList<GpuSummary> inventory = controller.ReadConfirmationInventory([legacy]);
        Assert.Equal(2, inventory.Count);
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([legacy], inventory));
    }

    [Fact]
    public void ConfirmationRejectsACoolerWithNoControlEntry()
    {
        FakeNvApiBackend backend = new();
        backend.RemoveControlEntry(0, 1);
        using NvFanController controller = new(backend);
        PendingTarget target = new(0, 1);
        IReadOnlyList<GpuSummary> inventory = controller.ReadConfirmationInventory([target]);
        FanChannelState fan = Assert.Single(Assert.Single(inventory).Fans, item => item.CoolerId == 1);
        Assert.Equal(FanControlMode.Manual, fan.Mode);
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([target], inventory));
    }

    [Fact]
    public void FanStopThroughASessionRequiresCapturedArbiters()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession();
        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetFanStop(false, session: session));
        Assert.Contains("did not capture", ex.Message, StringComparison.Ordinal);
        Assert.All(backend.Arbiters!, entry => Assert.True(entry.FanStopEnabled));
    }

    [Fact]
    public void SetDutyClampsAgainstReportedRange()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetDuty(10));
        Assert.Contains("range 30..100", ex.Message);
        StatusReport forced = controller.SetDuty(10, force: true);
        Assert.All(forced.Gpus[0].Fans, fan => Assert.Equal(10u, fan.DutyPercent));
    }

    [Fact]
    public void SetDutyCanTargetOneCooler()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        StatusReport report = controller.SetDuty(60, coolerId: 2);
        FanChannelState first = report.Gpus[0].Fans.Single(f => f.CoolerId == 1);
        FanChannelState second = report.Gpus[0].Fans.Single(f => f.CoolerId == 2);
        Assert.Equal(FanControlMode.Auto, first.Mode);
        Assert.Equal(FanControlMode.Manual, second.Mode);
        Assert.Equal(60u, second.DutyPercent);
    }

    [Fact]
    public void UnknownCoolerThrows()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        Assert.Throws<NvApiException>(() => controller.SetDuty(50, coolerId: 9));
    }

    [Fact]
    public void AutoRestoresHardwareCurve()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        _ = controller.SetDuty(70);
        StatusReport report = controller.SetAuto();
        Assert.All(report.Gpus[0].Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
        Assert.All(report.Gpus[0].Fans, fan => Assert.Equal(0u, fan.DutyPercent));
        Assert.All(report.Gpus[0].Fans, fan => Assert.Equal(0u, fan.TargetPercent));
    }

    [Fact]
    public void FanStopTogglesArbiters()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        StatusReport off = controller.SetFanStop(false);
        Assert.All(off.Gpus[0].Fans, fan => Assert.False(fan.FanStopEnabled));
        StatusReport on = controller.SetFanStop(true, coolerId: 1);
        Assert.Contains(on.Gpus[0].Fans, fan => fan.FanStopEnabled == true);
    }

    [Fact]
    public void FanStopFailsWhenArbitersMissing()
    {
        FakeNvApiBackend backend = new();
        backend.DisableArbiters();
        using NvFanController controller = new(backend);
        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetFanStop(false));
        Assert.Contains("Fan Arbiters", ex.Message);
    }

    [Fact]
    public void SessionRestoresSnapshot()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession();
        _ = controller.SetDuty(55, session: session);
        Assert.All(controller.Status().Gpus[0].Fans, fan => Assert.Equal(FanControlMode.Manual, fan.Mode));
        RestoreResult restored = session.Restore();
        Assert.True(restored.PreviousPolicy);
        Assert.All(controller.Status().Gpus[0].Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
        Assert.Equal(restored, session.Restore());
    }

    [Fact]
    public void SessionRestoreSkipsWhenNoWriteOccurred()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession();
        _ = controller.SetDuty(55);
        int writes = backend.SetControlCalls;
        RestoreResult restored = session.Restore();
        Assert.True(restored.PreviousPolicy);
        Assert.Equal(writes, backend.SetControlCalls);
        Assert.All(controller.Status().Gpus[0].Fans, fan => Assert.Equal(FanControlMode.Manual, fan.Mode));
    }

    [Fact]
    public void SessionRestoreKeepsUntargetedCoolerAndFanStop()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession(coolerId: 2);
        _ = controller.SetDuty(55, coolerId: 2, session: session);
        _ = controller.SetDuty(70, coolerId: 1);
        _ = controller.SetFanStop(false);

        RestoreResult restored = session.Restore();
        Assert.True(restored.PreviousPolicy);

        StatusReport report = controller.Status();
        FanChannelState first = report.Gpus[0].Fans.Single(f => f.CoolerId == 1);
        FanChannelState second = report.Gpus[0].Fans.Single(f => f.CoolerId == 2);
        Assert.Equal(FanControlMode.Manual, first.Mode);
        Assert.Equal(70u, first.DutyPercent);
        Assert.Equal(FanControlMode.Auto, second.Mode);
        Assert.All(report.Gpus[0].Fans, fan => Assert.False(fan.FanStopEnabled));
    }

    [Fact]
    public void SessionRestoreFailsWhenLiveControlReadFailsForOneCooler()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession(coolerId: 2, restoreArbiters: true);
        _ = controller.SetDuty(55, coolerId: 2, session: session);
        _ = controller.SetDuty(70, coolerId: 1);
        _ = controller.SetFanStop(false, coolerId: 2);
        backend.FailGetFanControl = true;

        RestoreResult restored = session.Restore();
        Assert.True(restored.Failed);
        Assert.False(session.IsRestored);
        Assert.Contains("live control read failed", restored.Error);

        backend.FailGetFanControl = false;
        StatusReport report = controller.Status();
        FanChannelState first = report.Gpus[0].Fans.Single(f => f.CoolerId == 1);
        FanChannelState second = report.Gpus[0].Fans.Single(f => f.CoolerId == 2);
        Assert.Equal(70u, first.DutyPercent);
        Assert.Equal(55u, second.DutyPercent);
        Assert.NotNull(backend.Arbiters);
        Assert.Contains(backend.Arbiters, a => a.Index == 2 && a.FanStopEnabled);

        RestoreResult retried = session.Restore();
        Assert.True(retried.PreviousPolicy);
        Assert.True(session.IsRestored);
        Assert.Equal(FanControlMode.Auto, controller.Status().Gpus[0].Fans.Single(f => f.CoolerId == 2).Mode);
        Assert.Equal(70u, controller.Status().Gpus[0].Fans.Single(f => f.CoolerId == 1).DutyPercent);
    }

    [Fact]
    public void SessionRestoreFailsWhenLiveListOmitsACapturedCooler()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession();
        _ = controller.SetDuty(55, session: session);
        backend.RemoveCooler(2);

        RestoreResult restored = session.Restore();
        Assert.True(restored.Failed);
        Assert.False(session.IsRestored);
        Assert.Contains("missing from live control", restored.Error);
        Assert.Equal(55u, controller.Status().Gpus[0].Fans.Single(f => f.CoolerId == 1).DutyPercent);
    }

    [Fact]
    public void SessionRestoreFailsWhenLiveListIsEmptyButCoolersWereCaptured()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession();
        _ = controller.SetDuty(55, session: session);
        backend.RemoveCooler(1);
        backend.RemoveCooler(2);

        RestoreResult restored = session.Restore();
        Assert.True(restored.Failed);
        Assert.False(session.IsRestored);
        Assert.Contains("live control is empty", restored.Error);
    }

    [Fact]
    public void FailedRestoreClosesSessionToNewDutyWrites()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession(coolerId: 2);
        _ = controller.SetDuty(55, coolerId: 2, session: session);
        backend.FailGetFanControl = true;

        Assert.True(session.Restore().Failed);
        Assert.False(session.IsRestored);
        Assert.True(session.WritesClosed);

        backend.FailGetFanControl = false;
        NvApiException ex = Assert.Throws<NvApiException>(
            () => controller.SetDuty(60, coolerId: 2, session: session));
        Assert.Contains("restore is in progress", ex.Message);
        Assert.True(session.Restore().PreviousPolicy);
    }

    [Fact]
    public void RetriedRestoreKeepsEarlierAutoFallbackOutcome()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        using NvFanController controller = new(backend);
        _ = controller.SetDuty(70);
        using FanControlSession session = controller.BeginSession();
        _ = controller.SetDuty(55, session: session);

        // GPU 0: restore fails, auto fallback succeeds. GPU 1: restore and fallback both fail.
        backend.SetControlFailures.Enqueue(true);
        backend.SetControlFailures.Enqueue(false);
        backend.SetControlFailures.Enqueue(true);
        backend.SetControlFailures.Enqueue(true);

        RestoreResult first = session.Restore();
        Assert.True(first.Failed);
        Assert.False(session.IsRestored);

        RestoreResult retried = session.Restore();
        Assert.False(retried.Failed);
        Assert.True(retried.AutoFallback);
        Assert.False(retried.PreviousPolicy);
        Assert.True(session.IsRestored);
        Assert.All(controller.Status(0).Gpus.Single().Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
        Assert.All(controller.Status(1).Gpus.Single().Fans, fan =>
        {
            Assert.Equal(FanControlMode.Manual, fan.Mode);
            Assert.Equal(70u, fan.DutyPercent);
        });
    }

    [Fact]
    public void RetriedArbiterRestoreLeavesAutoFallbackInPlace()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        _ = controller.SetDuty(70);
        using FanControlSession session = controller.BeginSession(restoreArbiters: true);
        _ = controller.SetDuty(55, session: session);
        _ = controller.SetFanStop(false);

        // Previous-policy write fails, auto fallback works; arbiter restore then fails.
        backend.SetControlFailures.Enqueue(true);
        backend.SetControlFailures.Enqueue(false);
        backend.FailSetArbiters = true;

        RestoreResult first = session.Restore();
        Assert.True(first.Failed);
        Assert.False(session.IsRestored);

        backend.FailSetArbiters = false;
        RestoreResult retried = session.Restore();
        Assert.False(retried.PreviousPolicy);
        Assert.True(retried.AutoFallback);
        Assert.True(session.IsRestored);
        Assert.All(controller.Status().Gpus.Single().Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
        Assert.NotNull(backend.Arbiters);
        Assert.All(backend.Arbiters, entry => Assert.True(entry.FanStopEnabled));
    }

    [Fact]
    public void AutoFallbackLeavesCoolersThatAppearedAfterCapture()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession();
        _ = controller.SetDuty(55, session: session);
        backend.AddCooler(3);
        _ = controller.SetDuty(40, coolerId: 3);
        backend.SetControlFailures.Enqueue(true);
        backend.SetControlFailures.Enqueue(false);

        RestoreResult restored = session.Restore();
        Assert.True(restored.AutoFallback);
        Assert.All(
            controller.Status().Gpus.Single().Fans.Where(fan => fan.CoolerId != 3),
            fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
        FanChannelState added = controller.Status().Gpus.Single().Fans.Single(fan => fan.CoolerId == 3);
        Assert.Equal(FanControlMode.Manual, added.Mode);
        Assert.Equal(40u, added.DutyPercent);
    }

    [Fact]
    public void RecoveryHintsKeepTheSelectedFan()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        using NvFanController controller = new(backend);
        backend.SetControlFailures.Enqueue(false);
        backend.SetControlFailures.Enqueue(true);
        NvApiException duty = Assert.Throws<NvApiException>(() => controller.SetDuty(55, coolerId: 1));
        Assert.Contains("otc auto --fan 1", duty.Message);

        backend.SetControlFailures.Enqueue(false);
        backend.SetControlFailures.Enqueue(true);
        NvApiException auto = Assert.Throws<NvApiException>(() => controller.SetAuto(coolerId: 2));
        Assert.Contains("otc auto --fan 2", auto.Message);

        backend.FailSetArbitersOnCall = 2;
        NvApiException stop = Assert.Throws<NvApiException>(() => controller.SetFanStop(false, coolerId: 1));
        Assert.Contains("otc fan-stop off --fan 1", stop.Message);
    }

    [Fact]
    public void SessionRejectsCoolerThatAppearedAfterCapture()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession();
        backend.AddCooler(3);

        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetDuty(50, session: session));
        Assert.Contains("appeared after the fan session started", ex.Message);
        Assert.Equal(0, backend.SetControlCalls);
    }

    [Fact]
    public void StatusWithSessionUsesCapturedHandle()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        backend.TemperatureC = 40;
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession(gpuIndex: 0);
        backend.SwapEnumerationHandles(0, 1);

        Assert.Equal(40, controller.Status(0, session).Gpus.Single().TemperatureC);
        Assert.Equal(52, controller.Status(0).Gpus.Single().TemperatureC);
    }

    [Fact]
    public void OneShotDutyFailureNamesGpusAlreadyChanged()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        using NvFanController controller = new(backend);
        backend.SetControlFailures.Enqueue(false);
        backend.SetControlFailures.Enqueue(true);

        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetDuty(55));
        Assert.Contains("GPU 1 duty write failed", ex.Message);
        Assert.Contains("GPU(s) 0 were already changed", ex.Message);
        Assert.All(controller.Status(0).Gpus.Single().Fans, fan => Assert.Equal(FanControlMode.Manual, fan.Mode));
    }

    [Fact]
    public void AutoValidatesEveryGpuBeforeWriting()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1, withCoolers: false);
        using NvFanController controller = new(backend);

        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetAuto(coolerId: 2));
        Assert.Contains("GPU 1 has no cooler 2", ex.Message);
        Assert.Equal(0, backend.SetControlCalls);
    }

    [Fact]
    public void FanStopValidatesEveryGpuBeforeWriting()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1, withCoolers: false);
        using NvFanController controller = new(backend);

        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetFanStop(false, coolerId: 1));
        Assert.Contains("GPU 1 has no fan-stop arbiter 1", ex.Message);
        Assert.NotNull(backend.Arbiters);
        Assert.All(backend.Arbiters, a => Assert.True(a.FanStopEnabled));
    }

    [Fact]
    public void FanStopPartialFailureHintIncludesRequestedState()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        using NvFanController controller = new(backend);
        backend.FailSetArbitersOnCall = 2;

        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetFanStop(false));
        Assert.Contains("GPU(s) 0 were already changed", ex.Message);
        Assert.Contains("otc fan-stop off", ex.Message);
    }

    [Fact]
    public void StatusReadFailureAfterWriteIsReportedAsApplied()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        backend.FailStatusAfterWrite = true;

        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetDuty(55));
        Assert.Contains("fan change was applied", ex.Message);
        Assert.Equal(1, backend.SetControlCalls);
    }

    [Fact]
    public void SessionRefusesWriteWhenLiveHandleDivergesFromCapture()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession(gpuIndex: 0);
        _ = controller.SetDuty(55, gpuIndex: 0, session: session);
        int writes = backend.SetControlCalls;
        backend.SwapEnumerationHandles(0, 1);

        NvApiException ex = Assert.Throws<NvApiException>(
            () => controller.SetDuty(60, gpuIndex: 0, session: session));
        Assert.Contains("handle changed", ex.Message);
        Assert.Equal(writes, backend.SetControlCalls);

        // Index 0 now enumerates the GPU that was never written; index 1 is the captured one.
        Assert.All(controller.Status(0).Gpus.Single().Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
        Assert.All(controller.Status(1).Gpus.Single().Fans, fan => Assert.Equal(55u, fan.DutyPercent));

        // Recovery still targets the captured handle, which is now enumerated at index 1.
        RestoreResult restored = session.Restore();
        Assert.True(restored.PreviousPolicy);
        Assert.All(controller.Status(1).Gpus.Single().Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
    }

    [Fact]
    public void SetDutyRejectsSessionFromAnotherController()
    {
        using NvFanController owner = new(new FakeNvApiBackend());
        using NvFanController other = new(new FakeNvApiBackend());
        using FanControlSession session = owner.BeginSession();
        NvApiException ex = Assert.Throws<NvApiException>(() => other.SetDuty(40, session: session));
        Assert.Contains("does not belong", ex.Message);
    }

    [Fact]
    public void SetDutyRejectsCoolerOutsideSessionScope()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession(coolerId: 2);
        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetDuty(40, coolerId: 1, session: session));
        Assert.Contains("outside the fan session scope", ex.Message);
        Assert.Equal(0, backend.SetControlCalls);
        Assert.All(controller.Status().Gpus[0].Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode));
    }

    [Fact]
    public void SetDutyRejectsWriteAfterRestore()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        using FanControlSession session = controller.BeginSession();
        _ = controller.SetDuty(55, session: session);
        _ = session.Restore();
        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetDuty(60, session: session));
        Assert.Contains("already restored", ex.Message);
    }

    [Fact]
    public void SessionArbiterRestoreKeepsUntargetedFanStop()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        using FanControlSession session = controller.BeginSession(coolerId: 1, restoreArbiters: true);
        _ = controller.SetDuty(40, coolerId: 1, session: session);
        _ = controller.SetFanStop(false);

        RestoreResult restored = session.Restore();
        Assert.True(restored.PreviousPolicy);
        Assert.NotNull(backend.Arbiters);
        Assert.Contains(backend.Arbiters, a => a.Index == 1 && a.FanStopEnabled);
        Assert.Contains(backend.Arbiters, a => a.Index == 2 && !a.FanStopEnabled);
    }

    [Fact]
    public void SetDutyDoesNotWriteWhenLaterGpuFailsRange()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        backend.SetCoolerLevels(1, 50, 100);
        using NvFanController controller = new(backend);
        NvApiException ex = Assert.Throws<NvApiException>(() => controller.SetDuty(40));
        Assert.Contains("range 50..100", ex.Message);
        Assert.Equal(0, backend.SetControlCalls);
        Assert.All(controller.Status().Gpus, gpu =>
            Assert.All(gpu.Fans, fan => Assert.Equal(FanControlMode.Auto, fan.Mode)));
    }

    [Fact]
    public void ApplyCurveDutyClampsToReportedRange()
    {
        using NvFanController controller = new(new FakeNvApiBackend());
        CurveConfig config = CurveConfig.Floor(10, 60, 80, 100, 0);
        int duty = controller.ApplyCurveDuty(config, 40, -1, gpuIndex: 0, coolerId: null);
        Assert.Equal(30, duty);
        Assert.All(controller.Status().Gpus[0].Fans, fan =>
        {
            Assert.Equal(FanControlMode.Manual, fan.Mode);
            Assert.Equal(30u, fan.DutyPercent);
        });
    }

    [Fact]
    public void ApplyCurveDutyClampsEmergencyToReportedMax()
    {
        FakeNvApiBackend backend = new();
        backend.SetCoolerLevels(0, 30, 90);
        using NvFanController controller = new(backend);
        CurveConfig config = CurveConfig.Floor(35, 60, 80, 100, 0, emergencyC: 90);
        int duty = controller.ApplyCurveDuty(config, 90, -1, gpuIndex: 0, coolerId: null);
        Assert.Equal(90, duty);
        Assert.All(controller.Status().Gpus[0].Fans, fan =>
        {
            Assert.Equal(FanControlMode.Manual, fan.Mode);
            Assert.Equal(90u, fan.DutyPercent);
        });
    }

    [Fact]
    public void ApplyCurveDutyWritesOnlyOnChange()
    {
        FakeNvApiBackend backend = new();
        using NvFanController controller = new(backend);
        CurveConfig config = CurveConfig.Floor(35, 60, 80, 100, 0);
        int first = controller.ApplyCurveDuty(config, 40, -1, gpuIndex: 0, coolerId: null);
        Assert.Equal(35, first);
        int calls = backend.SetControlCalls;
        int second = controller.ApplyCurveDuty(config, 41, first, gpuIndex: 0, coolerId: null);
        Assert.Equal(35, second);
        Assert.Equal(calls, backend.SetControlCalls);
    }

    [Fact]
    public void ApplyCurveDutyWritesWhenAnySelectedGpuLacksMatchingCooler()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1, withCoolers: false);
        using NvFanController controller = new(backend);
        CurveConfig config = CurveConfig.Floor(35, 60, 80, 100, 0);
        _ = controller.SetDuty(35, gpuIndex: 0, force: true);
        int calls = backend.SetControlCalls;

        int duty = controller.ApplyCurveDuty(config, 40, -1, gpuIndex: null, coolerId: null);

        Assert.Equal(35, duty);
        Assert.True(backend.SetControlCalls > calls);
    }

    [Fact]
    public void ApplyCurveDutySkipsWriteWhenEverySelectedGpuMatches()
    {
        FakeNvApiBackend backend = new();
        backend.AddGpu(1);
        using NvFanController controller = new(backend);
        CurveConfig config = CurveConfig.Floor(35, 60, 80, 100, 0);
        _ = controller.SetDuty(35, gpuIndex: 0, force: true);
        _ = controller.SetDuty(35, gpuIndex: 1, force: true);
        int calls = backend.SetControlCalls;

        int duty = controller.ApplyCurveDuty(config, 40, 35, gpuIndex: null, coolerId: null);

        Assert.Equal(35, duty);
        Assert.Equal(calls, backend.SetControlCalls);
    }
}
