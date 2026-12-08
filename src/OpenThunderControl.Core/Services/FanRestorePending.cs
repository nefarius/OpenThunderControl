using System.Globalization;
using System.Text;

using OpenThunderControl.Models;

namespace OpenThunderControl.Services;

internal readonly record struct PendingTarget(int? GpuIndex, uint? CoolerId, PciIdentifiers? Pci = null);

internal readonly record struct CapturedGpu(int Index, PciIdentifiers Pci);

internal enum MarkerStatus
{
    Absent,
    Present,
    Unknown
}

internal enum RestoreSettlement
{
    Clear,
    VerifyPending,
    Settled,
    UnreadablePending,
    UnreadableSettled,
    Unverified
}

internal readonly record struct MarkerRead(MarkerStatus Status, IReadOnlyList<PendingTarget> Targets);

internal static class FanRestorePending
{
    private static string MarkerPath => Path.Combine(OtcPaths.DataDirectory, "fan-restore.pending");

    internal static uint StopExitCode(uint workerExitCode, bool markerConfirmed)
    {
        if (workerExitCode == 0 && !markerConfirmed)
        {
            return 1;
        }

        return workerExitCode;
    }

    internal static uint PublishedStopCode(uint reportedExitCode, MarkerStatus unverifiedAfterStop)
    {
        if (reportedExitCode != 0 && unverifiedAfterStop != MarkerStatus.Absent)
        {
            return 1;
        }

        return reportedExitCode;
    }

    internal static bool RetireStaleUnverifiedOnCleanStop(uint win32ExitCode)
    {
        return RetireStaleUnverifiedOnCleanStop(MarkerPath, win32ExitCode);
    }

    internal static bool RetireStaleUnverifiedOnCleanStop(string markerPath, uint win32ExitCode)
    {
        if (win32ExitCode != 0
            || Read(markerPath).Status != MarkerStatus.Absent
            || ReadSettled(markerPath) != MarkerStatus.Absent
            || ReadUnverified(markerPath) != MarkerStatus.Present)
        {
            return false;
        }

        Clear(UnverifiedPath(markerPath));
        return true;
    }

    internal static bool PurgeKeepsMarkerlessUnverified(
        bool registrationMissing,
        MarkerStatus pending,
        MarkerStatus unverified)
    {
        return registrationMissing
            && pending == MarkerStatus.Absent
            && unverified == MarkerStatus.Present;
    }

    internal static void DeleteDataDirectory(string directory, bool keepUnverifiedRecord)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        if (!keepUnverifiedRecord)
        {
            Directory.Delete(directory, recursive: true);
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(directory).ToArray())
        {
            string name = Path.GetFileName(entry);
            if (name.Equals("fan-restore.unverified", StringComparison.OrdinalIgnoreCase)
                || name.Equals("fan-restore.settled", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Directory.Exists(entry))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }
    }

    internal static void RequireReadableMarkerlessRecords()
    {
        RequireReadableMarkerlessRecords(MarkerPath);
    }

    internal static void RequireReadableMarkerlessRecords(string markerPath)
    {
        if (Read(markerPath).Status != MarkerStatus.Absent)
        {
            throw new InvalidOperationException("A pending marker is not a markerless restore record.");
        }

        if (ReadUnverified(markerPath) == MarkerStatus.Unknown)
        {
            throw new IOException("The unverified-restore record could not be read.");
        }

        if (ReadSettled(markerPath) == MarkerStatus.Unknown)
        {
            throw new IOException("The confirmation record could not be read.");
        }
    }

    internal static bool SessionlessStopConfirmsRestore(
        MarkerStatus pendingBefore,
        MarkerStatus unverified,
        bool markerCleared)
    {
        if (!markerCleared || pendingBefore == MarkerStatus.Unknown)
        {
            return false;
        }

        // No fan session ran. An absent marker does not confirm an earlier unverified
        // restore, and an unreadable unverified record is not proof the obligation is gone.
        return pendingBefore == MarkerStatus.Present || unverified == MarkerStatus.Absent;
    }

    public static bool NeedsConfirmation(uint win32ExitCode, bool pending)
    {
        return win32ExitCode == 1 || pending;
    }

    internal static bool NamesEveryGpu(IReadOnlyList<PendingTarget> targets)
    {
        if (targets.Count == 0)
        {
            return false;
        }

        foreach (PendingTarget target in targets)
        {
            if (target.GpuIndex is null)
            {
                return false;
            }
        }

        return true;
    }

    internal static RestoreSettlement Classify(
        uint win32ExitCode,
        MarkerStatus pending,
        MarkerStatus settled,
        bool unverifiedRetained = false)
    {
        if (pending == MarkerStatus.Unknown)
        {
            return RestoreSettlement.UnreadablePending;
        }

        bool isPending = pending == MarkerStatus.Present;
        // A retained markerless obligation stays in force when the confirmation record is
        // missing or unreadable, except a clean exit 0. An older worker reports 0 and
        // removes the pending marker without deleting this file, so that exit retires it.
        // A present confirmation record is the other exclusion.
        bool retainedMarkerless = unverifiedRetained
            && pending == MarkerStatus.Absent
            && settled != MarkerStatus.Present
            && !(win32ExitCode == 0 && settled == MarkerStatus.Absent);
        if (!NeedsConfirmation(win32ExitCode, isPending) && !retainedMarkerless)
        {
            return RestoreSettlement.Clear;
        }

        if (isPending)
        {
            return RestoreSettlement.VerifyPending;
        }

        if (settled == MarkerStatus.Unknown)
        {
            return RestoreSettlement.UnreadableSettled;
        }

        if (settled == MarkerStatus.Present)
        {
            return RestoreSettlement.Settled;
        }

        return RestoreSettlement.Unverified;
    }

    internal static void NoteReportedStop(uint reportedExitCode)
    {
        NoteReportedStop(MarkerPath, reportedExitCode);
    }

    internal static void NoteReportedStop(string markerPath, uint reportedExitCode)
    {
        MarkerStatus pending = Read(markerPath).Status;
        MarkerStatus settled = ReadSettled(markerPath);
        if (pending == MarkerStatus.Unknown)
        {
            return;
        }

        if (settled == MarkerStatus.Unknown)
        {
            // Exit 0 must not delete an unverified record while the confirmation file
            // cannot be read. Exit 1 with no pending marker still has to persist that
            // obligation, or the next readable stop has nothing left to refuse.
            if (reportedExitCode == 1 && pending == MarkerStatus.Absent)
            {
                RetainUnverified(markerPath);
            }

            return;
        }

        if (Classify(reportedExitCode, pending, settled) == RestoreSettlement.Unverified)
        {
            RetainUnverified(markerPath);
            return;
        }

        if (reportedExitCode == 0 || settled == MarkerStatus.Present)
        {
            Clear(UnverifiedPath(markerPath));
        }
    }

    internal static void RetainUnverifiedIfMarkerless()
    {
        RetainUnverifiedIfMarkerless(MarkerPath);
    }

    internal static void RetainUnverifiedIfMarkerless(string markerPath)
    {
        if (Read(markerPath).Status != MarkerStatus.Absent || ReadSettled(markerPath) == MarkerStatus.Present)
        {
            return;
        }

        if (ReadUnverified(markerPath) == MarkerStatus.Present)
        {
            return;
        }

        RetainUnverified(markerPath);
    }

    internal static MarkerStatus ReadUnverified()
    {
        return ReadUnverified(MarkerPath);
    }

    internal static MarkerStatus ReadUnverified(string markerPath)
    {
        return ReadPresence(UnverifiedPath(markerPath));
    }

    public static MarkerRead Read()
    {
        return Read(MarkerPath);
    }

    public static void Mark(int? gpuIndex, uint? coolerId)
    {
        Mark(MarkerPath, gpuIndex, coolerId);
    }

    public static void MarkCaptured(IReadOnlyList<CapturedGpu> gpus, uint? coolerId)
    {
        MarkCaptured(MarkerPath, gpus, coolerId);
    }

    public static void Clear()
    {
        Clear(MarkerPath);
    }

    internal static void Settle()
    {
        Settle(MarkerPath);
    }

    internal static MarkerStatus ReadSettled()
    {
        return ReadSettled(MarkerPath);
    }

    internal static MarkerRead Read(string markerPath)
    {
        try
        {
            using FileStream stream = new(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader reader = new(stream);
            return new MarkerRead(MarkerStatus.Present, Parse(reader.ReadToEnd()));
        }
        catch (FileNotFoundException)
        {
            return new MarkerRead(MarkerStatus.Absent, []);
        }
        catch (DirectoryNotFoundException)
        {
            return new MarkerRead(MarkerStatus.Absent, []);
        }
        catch (Exception)
        {
            return new MarkerRead(MarkerStatus.Unknown, []);
        }
    }

    internal static void Mark(string markerPath, int? gpuIndex, uint? coolerId)
    {
        Publish(markerPath, [new PendingTarget(gpuIndex, coolerId)]);
    }

    internal static void MarkCaptured(string markerPath, IReadOnlyList<CapturedGpu> gpus, uint? coolerId)
    {
        ArgumentNullException.ThrowIfNull(gpus);
        if (gpus.Count == 0)
        {
            throw new IOException("The fan session did not capture a GPU, so the restore marker was not written.");
        }

        MarkerRead current = Read(markerPath);
        if (current.Status == MarkerStatus.Unknown)
        {
            throw new IOException("The pending fan restore marker could not be read.");
        }

        List<PendingTarget> targets = [.. current.Targets];
        Dictionary<PciIdentifiers, HashSet<int>> capturedIndexes = [];
        foreach (CapturedGpu gpu in gpus)
        {
            if (!capturedIndexes.TryGetValue(gpu.Pci, out HashSet<int>? indexes))
            {
                indexes = [];
                capturedIndexes[gpu.Pci] = indexes;
            }

            indexes.Add(gpu.Index);
        }

        foreach (CapturedGpu gpu in gpus)
        {
            HashSet<int> existingIndexes = [];
            foreach (PendingTarget target in targets)
            {
                if (target.Pci == gpu.Pci && target.GpuIndex is int index)
                {
                    existingIndexes.Add(index);
                }
            }

            PendingTarget added = new(gpu.Index, coolerId, gpu.Pci);
            if (existingIndexes.Count <= 1 && capturedIndexes[gpu.Pci].Count == 1)
            {
                bool moved = false;
                for (int i = 0; i < targets.Count; i++)
                {
                    PendingTarget target = targets[i];
                    if (target.Pci == gpu.Pci && target.GpuIndex is not null)
                    {
                        targets[i] = target with { GpuIndex = gpu.Index };
                        moved = true;
                    }
                }

                if (!moved || !targets.Contains(added))
                {
                    targets.Add(added);
                }
            }
            else if (!targets.Contains(added))
            {
                targets.Add(added);
            }
        }

        WriteMarker(markerPath, targets);
    }

    internal static bool AllCapturedFansAreAutomatic(IReadOnlyList<PendingTarget> targets, IReadOnlyList<GpuSummary> gpus)
    {
        if (targets.Count == 0)
        {
            return false;
        }

        foreach (PendingTarget target in targets)
        {
            if (target.GpuIndex is null)
            {
                return false;
            }
        }

        foreach (PendingTarget target in targets)
        {
            if (target.Pci is not null)
            {
                continue;
            }

            // An index without a PCI identity can name a different GPU once more than one card is enumerated.
            if (gpus.Count != 1 || gpus[0].Index != target.GpuIndex || !FansAreAutomatic(gpus[0], target.CoolerId))
            {
                return false;
            }
        }

        Dictionary<PciIdentifiers, List<PendingTarget>> grouped = [];
        foreach (PendingTarget target in targets)
        {
            if (target.Pci is not PciIdentifiers pci)
            {
                continue;
            }

            if (!grouped.TryGetValue(pci, out List<PendingTarget>? group))
            {
                group = [];
                grouped[pci] = group;
            }

            group.Add(target);
        }

        foreach ((PciIdentifiers pci, List<PendingTarget> group) in grouped)
        {
            List<GpuSummary> live = [];
            foreach (GpuSummary gpu in gpus)
            {
                if (gpu.Pci == pci)
                {
                    live.Add(gpu);
                }
            }

            HashSet<int> indexes = [];
            foreach (PendingTarget target in group)
            {
                if (target.GpuIndex is int index)
                {
                    indexes.Add(index);
                }
            }

            if (live.Count != indexes.Count)
            {
                return false;
            }

            foreach (GpuSummary gpu in live)
            {
                foreach (PendingTarget target in grouped[pci])
                {
                    if (!FansAreAutomatic(gpu, target.CoolerId))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static bool FansAreAutomatic(GpuSummary gpu, uint? coolerId)
    {
        bool any = false;
        foreach (FanChannelState fan in gpu.Fans)
        {
            if (coolerId is uint selected && fan.CoolerId != selected)
            {
                continue;
            }

            any = true;
            if (fan.Mode != FanControlMode.Auto)
            {
                return false;
            }
        }

        return any;
    }

    internal static void Settle(string markerPath)
    {
        WriteDurable(SettledPath(markerPath), "confirmed" + Environment.NewLine);
        Clear(markerPath);
        Clear(UnverifiedPath(markerPath));
    }

    internal static MarkerStatus ReadSettled(string markerPath)
    {
        return ReadPresence(SettledPath(markerPath));
    }

    private static void Publish(string markerPath, IReadOnlyList<PendingTarget> added)
    {
        MarkerRead current = Read(markerPath);
        if (current.Status == MarkerStatus.Unknown)
        {
            throw new IOException("The pending fan restore marker could not be read.");
        }

        List<PendingTarget> targets = [.. current.Targets];

        foreach (PendingTarget target in added)
        {
            if (!targets.Contains(target))
            {
                targets.Add(target);
            }
        }

        WriteMarker(markerPath, targets);
    }

    private static void WriteMarker(string markerPath, IReadOnlyList<PendingTarget> targets)
    {
        string? directory = Path.GetDirectoryName(markerPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        WriteDurable(markerPath, FormatTargets(targets));
        DeleteSettled(markerPath);
    }

    private static void WriteDurable(string path, string content)
    {
        string temp = path + ".tmp";
        try
        {
            using (FileStream stream = new(
                temp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 256,
                FileOptions.WriteThrough))
            using (StreamWriter writer = new(stream))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
                // The original file is unchanged. A leftover temp file is not the marker.
            }

            throw;
        }
    }

    private static string FormatTargets(IReadOnlyList<PendingTarget> targets)
    {
        StringBuilder builder = new();
        foreach (PendingTarget target in targets)
        {
            builder.Append("gpu=");
            builder.Append(Format(target.GpuIndex));
            builder.Append(" cooler=");
            builder.Append(Format(target.CoolerId));
            if (target.Pci is PciIdentifiers pci)
            {
                builder.Append(" pci=");
                builder.Append(pci.DeviceId.ToString("X8", CultureInfo.InvariantCulture));
                builder.Append(':');
                builder.Append(pci.SubSystemId.ToString("X8", CultureInfo.InvariantCulture));
                builder.Append(':');
                builder.Append(pci.RevisionId.ToString("X8", CultureInfo.InvariantCulture));
                builder.Append(':');
                builder.Append(pci.ExtDeviceId.ToString("X8", CultureInfo.InvariantCulture));
            }

            builder.AppendLine();
        }

        return builder.ToString();
    }

    private static void DeleteSettled(string markerPath)
    {
        try
        {
            File.Delete(SettledPath(markerPath));
        }
        catch (Exception)
        {
            // The pending marker is already published and takes priority over a leftover confirmation.
        }
    }

    private static string SettledPath(string markerPath)
    {
        return SiblingPath(markerPath, "fan-restore.settled");
    }

    private static string UnverifiedPath(string markerPath)
    {
        return SiblingPath(markerPath, "fan-restore.unverified");
    }

    private static string SiblingPath(string markerPath, string fileName)
    {
        string? directory = Path.GetDirectoryName(markerPath);
        return Path.Combine(directory ?? string.Empty, fileName);
    }

    private static void RetainUnverified(string markerPath)
    {
        string path = UnverifiedPath(markerPath);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        WriteDurable(path, "unverified" + Environment.NewLine);
    }

    private static MarkerStatus ReadPresence(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            _ = stream.Length;
            return MarkerStatus.Present;
        }
        catch (FileNotFoundException)
        {
            return MarkerStatus.Absent;
        }
        catch (DirectoryNotFoundException)
        {
            return MarkerStatus.Absent;
        }
        catch (Exception)
        {
            return MarkerStatus.Unknown;
        }
    }

    internal static void Clear(string markerPath)
    {
        try
        {
            File.Delete(markerPath);
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static IReadOnlyList<PendingTarget> Parse(string text)
    {
        List<PendingTarget> targets = [];
        string[] lines = text.Split('\n');
        foreach (string raw in lines)
        {
            string line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 2 or > 3
                || !parts[0].StartsWith("gpu=", StringComparison.Ordinal)
                || !parts[1].StartsWith("cooler=", StringComparison.Ordinal)
                || (parts.Length == 3 && !parts[2].StartsWith("pci=", StringComparison.Ordinal)))
            {
                throw new FormatException("The pending fan restore marker is invalid.");
            }

            PciIdentifiers? pci = parts.Length == 3 ? ParsePci(parts[2]["pci=".Length..]) : null;
            targets.Add(new PendingTarget(ParseInt(parts[0]["gpu=".Length..]), ParseUInt(parts[1]["cooler=".Length..]), pci));
        }

        return targets;
    }

    private static int? ParseInt(string value)
    {
        if (value == "*")
        {
            return null;
        }

        return int.Parse(value, CultureInfo.InvariantCulture);
    }

    private static uint? ParseUInt(string value)
    {
        if (value == "*")
        {
            return null;
        }

        return uint.Parse(value, CultureInfo.InvariantCulture);
    }

    private static PciIdentifiers ParsePci(string value)
    {
        string[] parts = value.Split(':');
        if (parts.Length != 4)
        {
            throw new FormatException("The pending fan restore marker is invalid.");
        }

        return new PciIdentifiers(
            uint.Parse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            uint.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            uint.Parse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            uint.Parse(parts[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    private static string Format(int? value)
    {
        return value?.ToString(CultureInfo.InvariantCulture) ?? "*";
    }

    private static string Format(uint? value)
    {
        return value?.ToString(CultureInfo.InvariantCulture) ?? "*";
    }
}
