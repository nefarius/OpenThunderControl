using OpenThunderControl.Models;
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
    public void CapturedGpusKeepAnUnspecifiedTargetAndANamedOne()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.Mark(marker, null, null);
        FanRestorePending.Mark(marker, 3, 4);
        FanRestorePending.MarkCaptured(marker, [new CapturedGpu(0, PciA)], null);

        MarkerRead read = FanRestorePending.Read(marker);
        Assert.Equal(MarkerStatus.Present, read.Status);
        Assert.Equal(3, read.Targets.Count);
        Assert.Equal(new PendingTarget(null, null), read.Targets[0]);
        Assert.Equal(new PendingTarget(3, 4), read.Targets[1]);
        Assert.Equal(new PendingTarget(0, null, PciA), read.Targets[2]);
        Assert.False(FanRestorePending.NamesEveryGpu(read.Targets));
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

        FanRestorePending.MarkCaptured(marker, [new CapturedGpu(0, PciA)], null);

        MarkerRead read = FanRestorePending.Read(marker);
        Assert.Equal(MarkerStatus.Present, read.Status);
        Assert.Equal(new PendingTarget(0, null, PciA), Assert.Single(read.Targets));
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
        Assert.Equal(
            RestoreSettlement.Unverified,
            FanRestorePending.Classify(2, MarkerStatus.Absent, MarkerStatus.Absent, unverifiedRetained: true));
        Assert.Equal(
            RestoreSettlement.VerifyPending,
            FanRestorePending.Classify(2, MarkerStatus.Present, MarkerStatus.Absent, unverifiedRetained: true));
        Assert.Equal(
            RestoreSettlement.Settled,
            FanRestorePending.Classify(1, MarkerStatus.Absent, MarkerStatus.Present, unverifiedRetained: true));
        Assert.Equal(
            RestoreSettlement.UnreadableSettled,
            FanRestorePending.Classify(0, MarkerStatus.Absent, MarkerStatus.Unknown, unverifiedRetained: true));
        Assert.Equal(
            RestoreSettlement.UnreadableSettled,
            FanRestorePending.Classify(2, MarkerStatus.Absent, MarkerStatus.Unknown, unverifiedRetained: true));
        Assert.Equal(
            RestoreSettlement.Clear,
            FanRestorePending.Classify(0, MarkerStatus.Absent, MarkerStatus.Present, unverifiedRetained: true));
        Assert.Equal(
            RestoreSettlement.Clear,
            FanRestorePending.Classify(0, MarkerStatus.Absent, MarkerStatus.Unknown));
        Assert.Equal(
            RestoreSettlement.Clear,
            FanRestorePending.Classify(0, MarkerStatus.Absent, MarkerStatus.Absent, unverifiedRetained: true));
        Assert.Equal(1u, FanRestorePending.PublishedStopCode(2, MarkerStatus.Present));
        Assert.Equal(1u, FanRestorePending.PublishedStopCode(2, MarkerStatus.Unknown));
        Assert.Equal(0u, FanRestorePending.PublishedStopCode(0, MarkerStatus.Present));
        Assert.Equal(0u, FanRestorePending.PublishedStopCode(0, MarkerStatus.Unknown));
        Assert.Equal(2u, FanRestorePending.PublishedStopCode(2, MarkerStatus.Absent));
    }

    [Fact]
    public void ASessionlessStopDoesNotConfirmAMarkerlessUnverifiedRestore()
    {
        Assert.False(FanRestorePending.SessionlessStopConfirmsRestore(
            MarkerStatus.Absent,
            MarkerStatus.Present,
            markerCleared: true));
        Assert.False(FanRestorePending.SessionlessStopConfirmsRestore(
            MarkerStatus.Absent,
            MarkerStatus.Unknown,
            markerCleared: true));
        Assert.True(FanRestorePending.SessionlessStopConfirmsRestore(
            MarkerStatus.Absent,
            MarkerStatus.Absent,
            markerCleared: true));
        Assert.True(FanRestorePending.SessionlessStopConfirmsRestore(
            MarkerStatus.Present,
            MarkerStatus.Present,
            markerCleared: true));
        Assert.False(FanRestorePending.SessionlessStopConfirmsRestore(
            MarkerStatus.Unknown,
            MarkerStatus.Absent,
            markerCleared: true));
        Assert.False(FanRestorePending.SessionlessStopConfirmsRestore(
            MarkerStatus.Absent,
            MarkerStatus.Absent,
            markerCleared: false));
    }

    [Fact]
    public void ALaterFailureKeepsAMarkerlessUnverifiedRestore()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.NoteReportedStop(marker, 2);
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadUnverified(marker));

        FanRestorePending.NoteReportedStop(marker, 1);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));
        FanRestorePending.NoteReportedStop(marker, 2);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));

        FanRestorePending.Mark(marker, 0, null);
        FanRestorePending.NoteReportedStop(marker, 1);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));
        FanRestorePending.Settle(marker);
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadUnverified(marker));
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadSettled(marker));

        File.Delete(Path.Combine(dir.Path, "fan-restore.settled"));
        FanRestorePending.RetainUnverifiedIfMarkerless(marker);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));
        FanRestorePending.NoteReportedStop(marker, 0);
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadUnverified(marker));

        FanRestorePending.Mark(marker, 0, null);
        FanRestorePending.RetainUnverifiedIfMarkerless(marker);
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadUnverified(marker));

        FanRestorePending.Clear(marker);
        Directory.CreateDirectory(Path.Combine(dir.Path, "fan-restore.settled"));
        FanRestorePending.RetainUnverifiedIfMarkerless(marker);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));
    }

    [Fact]
    public void ExitOneRetainsUnverifiedWhenTheConfirmationRecordIsUnreadable()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        Directory.CreateDirectory(Path.Combine(dir.Path, "fan-restore.settled"));

        FanRestorePending.NoteReportedStop(marker, 2);
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadUnverified(marker));

        FanRestorePending.NoteReportedStop(marker, 1);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));
        FanRestorePending.NoteReportedStop(marker, 0);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));

        FanRestorePending.Mark(marker, 0, null);
        string unverified = Path.Combine(dir.Path, "fan-restore.unverified");
        File.Delete(unverified);
        FanRestorePending.NoteReportedStop(marker, 1);
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadUnverified(marker));
        Assert.Equal(MarkerStatus.Present, FanRestorePending.Read(marker).Status);
    }

    [Fact]
    public void ACleanExitRetiresAnUnverifiedRecordTheWorkerCouldNotDelete()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.NoteReportedStop(marker, 1);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));

        Assert.True(FanRestorePending.RetireStaleUnverifiedOnCleanStop(marker, 0));
        Assert.Equal(MarkerStatus.Absent, FanRestorePending.ReadUnverified(marker));
        Assert.False(FanRestorePending.RetireStaleUnverifiedOnCleanStop(marker, 0));

        FanRestorePending.NoteReportedStop(marker, 1);
        Assert.False(FanRestorePending.RetireStaleUnverifiedOnCleanStop(marker, 1));
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));
    }

    [Fact]
    public void AMissingRegistrationDoesNotRetireAMarkerlessUnverifiedRecord()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.NoteReportedStop(marker, 1);
        FanRestorePending.RequireReadableMarkerlessRecords(marker);
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));

        Directory.CreateDirectory(Path.Combine(dir.Path, "fan-restore.settled"));
        Assert.Throws<IOException>(() => FanRestorePending.RequireReadableMarkerlessRecords(marker));
        Assert.Equal(MarkerStatus.Present, FanRestorePending.ReadUnverified(marker));
    }

    [Fact]
    public void PurgeKeepsAReadableMarkerlessUnverifiedFileWhenTheRegistrationIsGone()
    {
        Assert.True(FanRestorePending.PurgeKeepsMarkerlessUnverified(
            registrationMissing: true,
            MarkerStatus.Absent,
            MarkerStatus.Present));
        Assert.False(FanRestorePending.PurgeKeepsMarkerlessUnverified(
            registrationMissing: false,
            MarkerStatus.Absent,
            MarkerStatus.Present));
        Assert.False(FanRestorePending.PurgeKeepsMarkerlessUnverified(
            registrationMissing: true,
            MarkerStatus.Present,
            MarkerStatus.Present));
        Assert.False(FanRestorePending.PurgeKeepsMarkerlessUnverified(
            registrationMissing: true,
            MarkerStatus.Absent,
            MarkerStatus.Absent));

        using TempDir dir = new();
        File.WriteAllText(Path.Combine(dir.Path, "config.json"), "{}");
        File.WriteAllText(Path.Combine(dir.Path, "fan-restore.unverified"), "unverified" + Environment.NewLine);
        File.WriteAllText(Path.Combine(dir.Path, "fan-restore.settled"), "settled" + Environment.NewLine);
        Directory.CreateDirectory(Path.Combine(dir.Path, "nested"));

        FanRestorePending.DeleteDataDirectory(dir.Path, keepUnverifiedRecord: true);

        Assert.True(File.Exists(Path.Combine(dir.Path, "fan-restore.unverified")));
        Assert.True(File.Exists(Path.Combine(dir.Path, "fan-restore.settled")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "config.json")));
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "nested")));

        FanRestorePending.DeleteDataDirectory(dir.Path, keepUnverifiedRecord: false);
        Assert.False(Directory.Exists(dir.Path));
    }

    [Fact]
    public void ConfirmationFollowsPciIdentityWhenEnumerationOrderChanges()
    {
        PendingTarget captured = new(0, null, PciA);
        GpuSummary reordered = Gpu(1, PciA, FanControlMode.Auto);
        GpuSummary other = Gpu(0, PciB, FanControlMode.Manual);
        Assert.True(FanRestorePending.AllCapturedFansAreAutomatic([captured], [other, reordered]));

        GpuSummary missing = Gpu(0, PciB, FanControlMode.Auto);
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([captured], [missing]));
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([new PendingTarget(null, null)], [reordered]));
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([captured], [reordered, Gpu(2, PciA, FanControlMode.Auto)]));

        PendingTarget firstTwin = new(0, null, PciA);
        PendingTarget secondTwin = new(1, null, PciA);
        GpuSummary remainingTwin = Gpu(0, PciA, FanControlMode.Auto);
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([firstTwin, secondTwin], [remainingTwin]));
        Assert.True(FanRestorePending.AllCapturedFansAreAutomatic(
            [firstTwin, secondTwin],
            [Gpu(0, PciA, FanControlMode.Auto), Gpu(1, PciA, FanControlMode.Auto)]));

        PendingTarget legacy = new(0, null);
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([legacy], [Gpu(0, PciB, FanControlMode.Auto), Gpu(1, PciA, FanControlMode.Manual)]));
        Assert.True(FanRestorePending.AllCapturedFansAreAutomatic([legacy], [Gpu(0, PciA, FanControlMode.Auto)]));
        Assert.False(FanRestorePending.AllCapturedFansAreAutomatic([new PendingTarget(1, null)], [Gpu(0, PciA, FanControlMode.Auto)]));

        PendingTarget coolerOne = new(0, 1, PciA);
        PendingTarget coolerTwo = new(0, 2, PciA);
        GpuSummary bothCoolers = new()
        {
            Index = 0,
            Name = "GPU 0",
            Pci = PciA,
            Fans =
            [
                new FanChannelState { CoolerId = 1, Mode = FanControlMode.Auto },
                new FanChannelState { CoolerId = 2, Mode = FanControlMode.Auto }
            ]
        };
        Assert.True(FanRestorePending.AllCapturedFansAreAutomatic([coolerOne, coolerTwo], [bothCoolers]));
    }

    [Fact]
    public void RecapturingOneCardReplacesItsIndexAndKeepsASecondCard()
    {
        using TempDir dir = new();
        string marker = Path.Combine(dir.Path, "fan-restore.pending");
        FanRestorePending.MarkCaptured(marker, [new CapturedGpu(0, PciA)], null);
        FanRestorePending.MarkCaptured(marker, [new CapturedGpu(1, PciA)], null);
        MarkerRead moved = FanRestorePending.Read(marker);
        Assert.Equal(new PendingTarget(1, null, PciA), Assert.Single(moved.Targets));

        FanRestorePending.MarkCaptured(marker, [new CapturedGpu(0, PciA), new CapturedGpu(1, PciA)], null);
        FanRestorePending.MarkCaptured(marker, [new CapturedGpu(0, PciA)], null);
        MarkerRead kept = FanRestorePending.Read(marker);
        Assert.Equal(2, kept.Targets.Count);
        Assert.Contains(new PendingTarget(0, null, PciA), kept.Targets);
        Assert.Contains(new PendingTarget(1, null, PciA), kept.Targets);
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

    private static readonly PciIdentifiers PciA = new(0x220410DE, 0x11111111, 0xA1, 0x2204);

    private static readonly PciIdentifiers PciB = new(0x220410DE, 0x22222222, 0xA1, 0x2204);

    private static GpuSummary Gpu(int index, PciIdentifiers pci, FanControlMode mode)
    {
        return new GpuSummary
        {
            Index = index,
            Name = "GPU " + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Pci = pci,
            Fans = [new FanChannelState { CoolerId = 1, Mode = mode }]
        };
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
