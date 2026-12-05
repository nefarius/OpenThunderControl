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
    public void CapturedGpusReplaceAnUnspecifiedTargetAndKeepANamedOne()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.Mark(marker, null, null);
        FanRestorePending.Mark(marker, 3, 4);
        FanRestorePending.MarkCaptured(marker, [0, 1], null);

        MarkerRead read = FanRestorePending.Read(marker);
        Assert.Equal(MarkerStatus.Present, read.Status);
        Assert.Equal(3, read.Targets.Count);
        Assert.Equal(new PendingTarget(3, 4), read.Targets[0]);
        Assert.Equal(new PendingTarget(0, null), read.Targets[1]);
        Assert.Equal(new PendingTarget(1, null), read.Targets[2]);
        Assert.False(File.Exists(marker + ".tmp"));
    }

    [Fact]
    public void SettlementRecordsConfirmationAndTheNextMarkerClearsIt()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.Mark(marker, 0, null);
        FanRestorePending.Settle(marker);
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.Read(marker).Status);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadSettled(marker));

        FanRestorePending.MarkCaptured(marker, [0], null);

        MarkerRead read = FanRestorePending.Read(marker);
        Assert.Equal(MarkerStatus.Present, read.Status);
        Assert.Equal(new PendingTarget(0, null), Assert.Single(read.Targets));
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadSettled(marker));
    }

    [Fact]
    public void FailedSettlementLeavesThePendingMarkerInPlace()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.Mark(marker, 1, 2);
        Directory.CreateDirectory(Path.Combine(dir.Path, "fan-restore.settled"));

        Assert.ThrowsAny<Exception>(() => FanRestorePending.Settle(marker));

        MarkerRead read = FanRestorePending.Read(marker);
        Assert.Equal(MarkerStatus.Present, read.Status);
        Assert.Equal(new PendingTarget(1, 2), Assert.Single(read.Targets));
        Assert.Equal(MarkerStatus.Unknown, FanRestorePending.ReadSettled(marker));
    }

    [Fact]
    public void SettlementFollowsTheMarkerAndTheConfirmationRecord()
    {
        Assert.Equal(RestoreSettlement.Clear, FanRestorePending.Classify(0, MarkerStatus.Absent, MarkerStatus.Present));
        Assert.Equal(RestoreSettlement.VerifyPending, FanRestorePending.Classify(1, MarkerStatus.Present, MarkerStatus.Present));
        Assert.Equal(RestoreSettlement.Settled, FanRestorePending.Classify(1, MarkerStatus.Absent, MarkerStatus.Present));
        Assert.Equal(RestoreSettlement.Unverified, FanRestorePending.Classify(1, MarkerStatus.Absent, MarkerStatus.Absent));
        Assert.Equal(RestoreSettlement.UnreadablePending, FanRestorePending.Classify(1, MarkerStatus.Unknown, MarkerStatus.Present));
        Assert.Equal(RestoreSettlement.UnreadableSettled, FanRestorePending.Classify(1, MarkerStatus.Absent, MarkerStatus.Unknown));
        Assert.Equal(RestoreSettlement.Clear, FanRestorePending.Classify(2, MarkerStatus.Absent, MarkerStatus.Absent));
    }

    [Fact]
    public void AnUnnamedGpuIsNotACompleteInventory()
    {
        Assert.False(FanRestorePending.NamesEveryGpu([]));
        Assert.False(FanRestorePending.NamesEveryGpu([new PendingTarget(null, null)]));
        Assert.True(FanRestorePending.NamesEveryGpu([new PendingTarget(0, null), new PendingTarget(1, 2)]));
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
