using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class ThunderMasterDetectorTests
{
    [Fact]
    public void AllowSkipsTheProbe()
    {
        bool called = false;
        ThunderMasterDetector.EnsureNotRunning(
            allowThunderMaster: true,
            detect: () =>
            {
                called = true;
                return Sample();
            });
        Assert.False(called);
    }

    [Fact]
    public void NoMatchAllowsExecution()
    {
        ThunderMasterDetector.EnsureNotRunning(allowThunderMaster: false, detect: () => null);
    }

    [Fact]
    public void ARunningProcessBlocksCliWriters()
    {
        NvApiException ex = Assert.Throws<NvApiException>(() =>
            ThunderMasterDetector.EnsureNotRunning(allowThunderMaster: false, detect: () => Sample()));
        Assert.Contains("ThPanel.exe", ex.Message, StringComparison.Ordinal);
        Assert.Contains("7728", ex.Message, StringComparison.Ordinal);
        Assert.Contains(ThunderMasterDetector.AllowOption, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("allowThunderMaster", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunningProcessBlocksTheServiceWithTheConfigOptOut()
    {
        NvApiException ex = Assert.Throws<NvApiException>(() =>
            ThunderMasterDetector.EnsureNotRunning(allowThunderMaster: false, detect: () => Sample(), forService: true));
        Assert.Contains("ThPanel.exe", ex.Message, StringComparison.Ordinal);
        Assert.Contains("7728", ex.Message, StringComparison.Ordinal);
        Assert.Contains("allowThunderMaster", ex.Message, StringComparison.Ordinal);
        Assert.Contains(ThunderMasterDetector.AllowOption, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ImageNameMatchDependsOnVersionMetadata()
    {
        Assert.True(ThunderMasterDetector.IsThunderMasterProcess("ThPanel.exe", null));
        Assert.True(ThunderMasterDetector.IsThunderMasterProcess(
            "thpanel.EXE",
            new ThunderMasterFileInfo("  ", "", null, null)));
        Assert.True(ThunderMasterDetector.IsThunderMasterProcess(
            "ThPanel.exe",
            new ThunderMasterFileInfo("Palit Microsystems Ltd.", null, null, null)));
        Assert.True(ThunderMasterDetector.IsThunderMasterProcess(
            "ThPanel.exe",
            new ThunderMasterFileInfo(null, "Thunder Master", null, null)));
        Assert.True(ThunderMasterDetector.IsThunderMasterProcess(
            "ThPanel.exe",
            new ThunderMasterFileInfo(null, null, "Thunder Master", null)));
        Assert.True(ThunderMasterDetector.IsThunderMasterProcess(
            "ThPanel.exe",
            new ThunderMasterFileInfo(null, null, null, "ThPanel.exe")));
        Assert.False(ThunderMasterDetector.IsThunderMasterProcess(
            "ThPanel.exe",
            new ThunderMasterFileInfo("Contoso", "Widget", "Widget", "Widget.exe")));
        Assert.False(ThunderMasterDetector.IsThunderMasterProcess(
            "notepad.exe",
            new ThunderMasterFileInfo("Palit Microsystems Ltd.", "Thunder Master", "Thunder Master", "ThPanel.exe")));
    }

    [Fact]
    public void DetectRunningIsEmptyOffWindows()
    {
        ThunderMasterProcess? running = ThunderMasterDetector.DetectRunning();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(running);
        }
    }

    private static ThunderMasterProcess Sample()
    {
        return new ThunderMasterProcess(7728, "ThPanel.exe", @"C:\Program Files\Thunder Master\ThPanel.exe");
    }
}
