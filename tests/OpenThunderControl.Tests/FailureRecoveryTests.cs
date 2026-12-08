using System.Runtime.Versioning;

using OpenThunderControl.Native;

namespace OpenThunderControl.Tests;

[SupportedOSPlatform("windows5.1.2600")]
public sealed class FailureRecoveryTests
{
    [Fact]
    public void EnablingRestartRequestsStartAccessAndDisablingDoesNot()
    {
        Assert.Equal(0x0002u, WindowsServiceManager.FailureRecoveryAccess(writingRestart: false));
        Assert.Equal(0x0012u, WindowsServiceManager.FailureRecoveryAccess(writingRestart: true));
    }

    [Fact]
    public void OnlyARestartActionNeedsToBeHeld()
    {
        Assert.False(WindowsServiceManager.FailureActionsLaunchAgain([]));
        Assert.False(WindowsServiceManager.FailureActionsLaunchAgain([new WindowsServiceManager.FailureAction(0, 0)]));
        Assert.True(WindowsServiceManager.FailureActionsLaunchAgain([new WindowsServiceManager.FailureAction(1, 5000)]));
        Assert.False(WindowsServiceManager.FailureActionsLaunchAgain(
        [
            new WindowsServiceManager.FailureAction(2, 0),
            new WindowsServiceManager.FailureAction(3, 0)
        ]));
        Assert.True(WindowsServiceManager.FailureActionsLaunchAgain(
        [
            new WindowsServiceManager.FailureAction(0, 0),
            new WindowsServiceManager.FailureAction(1, 0)
        ]));
    }

    [Fact]
    public void FailureActionSnapshotRoundTripsThePreviousPolicy()
    {
        WindowsServiceManager.FailureActionSnapshot snapshot = new(
            86400,
            "reboot now",
            "otc.exe --restore",
            [
                new WindowsServiceManager.FailureAction(1, 5000),
                new WindowsServiceManager.FailureAction(0, 0)
            ]);
        WindowsServiceManager.FailureActionSnapshot parsed = WindowsServiceManager.ParseFailureActions(
            WindowsServiceManager.FormatFailureActions(snapshot));
        Assert.Equal(snapshot.ResetPeriod, parsed.ResetPeriod);
        Assert.Equal(snapshot.RebootMessage, parsed.RebootMessage);
        Assert.Equal(snapshot.Command, parsed.Command);
        Assert.Equal(snapshot.Actions, parsed.Actions);
        Assert.Throws<FormatException>(() => WindowsServiceManager.ParseFailureActions("nope\n"));

        WindowsServiceManager.FailureAction[] many = new WindowsServiceManager.FailureAction[17];
        for (int i = 0; i < many.Length; i++)
        {
            many[i] = new WindowsServiceManager.FailureAction(1, (uint)(1000 * (i + 1)));
        }

        WindowsServiceManager.FailureActionSnapshot wide = snapshot with { Actions = many };
        WindowsServiceManager.FailureActionSnapshot parsedWide = WindowsServiceManager.ParseFailureActions(
            WindowsServiceManager.FormatFailureActions(wide));
        Assert.Equal(17, parsedWide.Actions.Length);
        Assert.Equal(wide.Actions, parsedWide.Actions);
    }

    [Fact]
    public void ASuppressedPolicyKeepsTheCommandAndRebootMessageTheSchedulerRetains()
    {
        WindowsServiceManager.FailureActionSnapshot saved = new(
            86400,
            "reboot now",
            "otc.exe --restore",
            [new WindowsServiceManager.FailureAction(1, 5000)]);
        WindowsServiceManager.FailureActionSnapshot live = saved with
        {
            Actions = [new WindowsServiceManager.FailureAction(0, 0)]
        };
        Assert.True(WindowsServiceManager.HeldRecoveryStillMatches(saved, live));
        Assert.False(WindowsServiceManager.HeldRecoveryStillMatches(saved, live with { Command = null }));
    }

    [Fact]
    public void AHoldIdTravelsWithTheSnapshotAndTellsTwoRefusalsApart()
    {
        WindowsServiceManager.FailureActionSnapshot snapshot = new(
            86400,
            null,
            null,
            [new WindowsServiceManager.FailureAction(1, 5000)]);
        string first = WindowsServiceManager.FormatFailureActions(snapshot, "aaaa");
        string second = WindowsServiceManager.FormatFailureActions(snapshot, "bbbb");
        Assert.Equal("aaaa", WindowsServiceManager.ParseHoldId(first));
        Assert.Equal("bbbb", WindowsServiceManager.ParseHoldId(second));
        Assert.Null(WindowsServiceManager.ParseHoldId(WindowsServiceManager.FormatFailureActions(snapshot)));
        Assert.Equal(snapshot.Actions, WindowsServiceManager.ParseFailureActions(first).Actions);
    }

    [Fact]
    public void AHeldRecoveryIsAppliedOnlyWhileTheLivePolicyIsStillCleared()
    {
        WindowsServiceManager.FailureActionSnapshot saved = new(
            86400,
            null,
            null,
            [new WindowsServiceManager.FailureAction(1, 5000), new WindowsServiceManager.FailureAction(1, 15000)]);
        WindowsServiceManager.FailureActionSnapshot cleared = new(
            86400,
            null,
            null,
            [new WindowsServiceManager.FailureAction(0, 0), new WindowsServiceManager.FailureAction(0, 0)]);
        Assert.True(WindowsServiceManager.HeldRecoveryStillMatches(saved, cleared));
        Assert.False(WindowsServiceManager.HeldRecoveryStillMatches(saved, saved));
        Assert.False(WindowsServiceManager.HeldRecoveryStillMatches(saved, cleared with { ResetPeriod = 1 }));
    }
}
