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
    public void OnlyARealFailureActionNeedsToBeHeld()
    {
        Assert.False(WindowsServiceManager.FailureActionsLaunchAgain([]));
        Assert.False(WindowsServiceManager.FailureActionsLaunchAgain([new WindowsServiceManager.FailureAction(0, 0)]));
        Assert.True(WindowsServiceManager.FailureActionsLaunchAgain([new WindowsServiceManager.FailureAction(1, 5000)]));
        Assert.True(WindowsServiceManager.FailureActionsLaunchAgain(
        [
            new WindowsServiceManager.FailureAction(0, 0),
            new WindowsServiceManager.FailureAction(2, 0)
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
    }
}
