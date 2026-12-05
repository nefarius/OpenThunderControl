using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class FanRestorePendingTests
{
    [Theory]
    [InlineData(0u, false, false)]
    [InlineData(2u, false, false)]
    [InlineData(5u, false, false)]
    [InlineData(1u, false, true)]
    [InlineData(1u, true, true)]
    [InlineData(0u, true, true)]
    [InlineData(2u, true, true)]
    [InlineData(5u, true, true)]
    public void ConfirmationFollowsFailedRestoreOrALeftPendingMarker(uint exitCode, bool pending, bool expected)
    {
        Assert.Equal(expected, FanRestorePending.NeedsConfirmation(exitCode, pending));
    }

    [Fact]
    public void MarkKeepsEarlierTargetsAndPublishesOnlyACompleteFile()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.Mark(marker, 1, 2);
        FanRestorePending.Mark(marker, null, null);

        MarkerRead read = FanRestorePending.Read(marker);
        Assert.Equal(MarkerStatus.Present, read.Status);
        Assert.Equal(new PendingTarget(1, 2), read.Targets[0]);
        Assert.Equal(new PendingTarget(null, null), read.Targets[1]);
        Assert.Equal(2, read.Targets.Count);
        Assert.False(File.Exists(marker + ".tmp"));
    }

    [Fact]
    public void FailedMarkLeavesAnExistingMarkerInPlace()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.Mark(marker, 1, 2);
        Directory.CreateDirectory(marker + ".tmp");

        Assert.ThrowsAny<Exception>(() => FanRestorePending.Mark(marker, 3, 4));

        MarkerRead read = FanRestorePending.Read(marker);
        Assert.Equal(MarkerStatus.Present, read.Status);
        Assert.Equal(new PendingTarget(1, 2), Assert.Single(read.Targets));
    }

    [Fact]
    public void MissingMarkerIsAbsentAndAnUnreadablePathIsNot()
    {
        using TempDir dir = new();
        string missing = Path.Combine(dir.Path, "missing");
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.Read(missing).Status);

        string blocked = Path.Combine(dir.Path, "blocked");
        Directory.CreateDirectory(blocked);
        Assert.Equal(MarkerStatus.Unknown, FanRestorePending.Read(blocked).Status);
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "otc-marker-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
