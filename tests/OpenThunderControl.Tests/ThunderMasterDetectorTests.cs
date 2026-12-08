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
        ThunderMasterRunningException ex = Assert.Throws<ThunderMasterRunningException>(() =>
            ThunderMasterDetector.EnsureNotRunning(allowThunderMaster: false, detect: () => Sample()));
        Assert.Contains("ThPanel.exe", ex.Message, StringComparison.Ordinal);
        Assert.Contains("7728", ex.Message, StringComparison.Ordinal);
        Assert.Contains(ThunderMasterDetector.AllowOption, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("allowThunderMaster", ex.Message, StringComparison.Ordinal);
        Assert.True(ThunderMasterDetector.IsAdmissionRefusal(ex));
    }

    [Fact]
    public void ARunningProcessBlocksTheServiceWithTheConfigOptOut()
    {
        ThunderMasterRunningException ex = Assert.Throws<ThunderMasterRunningException>(() =>
            ThunderMasterDetector.EnsureNotRunning(allowThunderMaster: false, detect: () => Sample(), forService: true));
        Assert.Contains("ThPanel.exe", ex.Message, StringComparison.Ordinal);
        Assert.Contains("7728", ex.Message, StringComparison.Ordinal);
        Assert.Contains("allowThunderMaster", ex.Message, StringComparison.Ordinal);
        Assert.Contains(ThunderMasterDetector.AllowOption, ex.Message, StringComparison.Ordinal);
        Assert.True(ThunderMasterDetector.IsAdmissionRefusal(ex));
        Assert.False(ThunderMasterDetector.IsAdmissionRefusal(new NvApiException("NVAPI is not ready.")));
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

    [Fact]
    public void VersionInfoAllowsOnlyAResolvedFixedLocalVolume()
    {
        int queries = 0;
        ImageVolume? Local(string path)
        {
            queries++;
            return new ImageVolume(ThunderMasterDetector.FixedDriveType, @"\Device\HarddiskVolume3");
        }

        Assert.True(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"C:\Program Files\Thunder Master\ThPanel.exe",
            Local,
            _ => false,
            _ => @"C:\"));
        Assert.Equal(1, queries);

        queries = 0;
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"\\server\share\ThPanel.exe",
            _ =>
            {
                queries++;
                return Local(@"C:\unused");
            }));
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(@"\\?\UNC\server\share\ThPanel.exe", Local));
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(@"//server/share/ThPanel.exe", Local));
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(@"\??\UNC\server\share\ThPanel.exe", Local));
        Assert.Equal(0, queries);

        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"Z:\Thunder\ThPanel.exe",
            _ => new ImageVolume(4, @"\Device\LanmanRedirector\;Z:0\server\share")));
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"Z:\Thunder\ThPanel.exe",
            _ => new ImageVolume(ThunderMasterDetector.FixedDriveType, @"\Device\Mup\;Z:0\server\share")));

        List<string> queried = [];
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"S:\Thunder\ThPanel.exe",
            path =>
            {
                queried.Add(path);
                if (path.StartsWith(@"S:\", StringComparison.OrdinalIgnoreCase))
                {
                    return new ImageVolume(ThunderMasterDetector.FixedDriveType, @"\??\Z:\share");
                }

                return new ImageVolume(4, @"\Device\LanmanRedirector\;Z:0\server\share");
            }));
        Assert.Contains(@"Z:\share\Thunder\ThPanel.exe", queried);

        queried.Clear();
        bool resolved = false;
        Assert.True(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"S:\Thunder\ThPanel.exe",
            path =>
            {
                queried.Add(path);
                if (path.StartsWith(@"S:\", StringComparison.OrdinalIgnoreCase))
                {
                    return new ImageVolume(ThunderMasterDetector.FixedDriveType, @"\??\C:\Real");
                }

                return new ImageVolume(ThunderMasterDetector.FixedDriveType, @"\Device\HarddiskVolume2");
            },
            _ => false,
            path =>
            {
                resolved = true;
                return path[..3];
            }));
        Assert.Contains(@"C:\Real\Thunder\ThPanel.exe", queried);
        Assert.True(resolved);

        resolved = false;
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"C:\link\ThPanel.exe",
            _ => new ImageVolume(ThunderMasterDetector.FixedDriveType, @"\Device\HarddiskVolume3"),
            component => component.Equals(@"C:\link", StringComparison.OrdinalIgnoreCase),
            _ =>
            {
                resolved = true;
                return @"C:\";
            }));
        Assert.False(resolved);
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"C:\Program Files\Thunder Master\ThPanel.exe",
            _ => new ImageVolume(ThunderMasterDetector.FixedDriveType, @"\Device\HarddiskVolume3"),
            _ => false,
            _ => @"C:\Mount\"));
        Assert.False(ThunderMasterDetector.VolumeAllowsVersionInfo(
            @"C:\Program Files\Thunder Master\ThPanel.exe",
            _ => new ImageVolume(2, @"\Device\HarddiskVolume3")));
    }

    private static ThunderMasterProcess Sample()
    {
        return new ThunderMasterProcess(7728, "ThPanel.exe", @"C:\Program Files\Thunder Master\ThPanel.exe");
    }
}
