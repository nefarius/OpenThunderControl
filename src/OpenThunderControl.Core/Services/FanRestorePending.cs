using System.Globalization;
using System.Text;

namespace OpenThunderControl.Services;

internal readonly record struct PendingTarget(int? GpuIndex, uint? CoolerId);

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

    internal static RestoreSettlement Classify(uint win32ExitCode, MarkerStatus pending, MarkerStatus settled)
    {
        if (pending == MarkerStatus.Unknown)
        {
            return RestoreSettlement.UnreadablePending;
        }

        bool isPending = pending == MarkerStatus.Present;
        if (!NeedsConfirmation(win32ExitCode, isPending))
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

    public static MarkerRead Read()
    {
        return Read(MarkerPath);
    }

    public static void Mark(int? gpuIndex, uint? coolerId)
    {
        Mark(MarkerPath, gpuIndex, coolerId);
    }

    public static void MarkCaptured(IReadOnlyList<int> gpuIndexes, uint? coolerId)
    {
        MarkCaptured(MarkerPath, gpuIndexes, coolerId);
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
        Publish(markerPath, [new PendingTarget(gpuIndex, coolerId)], replaceUnspecifiedGpus: false);
    }

    internal static void MarkCaptured(string markerPath, IReadOnlyList<int> gpuIndexes, uint? coolerId)
    {
        ArgumentNullException.ThrowIfNull(gpuIndexes);
        if (gpuIndexes.Count == 0)
        {
            throw new IOException("The fan session did not capture a GPU, so the restore marker was not written.");
        }

        PendingTarget[] added = new PendingTarget[gpuIndexes.Count];
        for (int i = 0; i < gpuIndexes.Count; i++)
        {
            added[i] = new PendingTarget(gpuIndexes[i], coolerId);
        }

        Publish(markerPath, added, replaceUnspecifiedGpus: true);
    }

    internal static void Settle(string markerPath)
    {
        WriteDurable(SettledPath(markerPath), "confirmed" + Environment.NewLine);
        Clear(markerPath);
    }

    internal static MarkerStatus ReadSettled(string markerPath)
    {
        return ReadPresence(SettledPath(markerPath));
    }

    private static void Publish(string markerPath, IReadOnlyList<PendingTarget> added, bool replaceUnspecifiedGpus)
    {
        MarkerRead current = Read(markerPath);
        if (current.Status == MarkerStatus.Unknown)
        {
            throw new IOException("The pending fan restore marker could not be read.");
        }

        List<PendingTarget> targets = [];
        foreach (PendingTarget target in current.Targets)
        {
            if (replaceUnspecifiedGpus && target.GpuIndex is null)
            {
                continue;
            }

            targets.Add(target);
        }

        foreach (PendingTarget target in added)
        {
            if (!targets.Contains(target))
            {
                targets.Add(target);
            }
        }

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
            builder.AppendLine(Format(target.CoolerId));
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
        string? directory = Path.GetDirectoryName(markerPath);
        return Path.Combine(directory ?? string.Empty, "fan-restore.settled");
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
            if (parts.Length != 2 || !parts[0].StartsWith("gpu=", StringComparison.Ordinal) || !parts[1].StartsWith("cooler=", StringComparison.Ordinal))
            {
                throw new FormatException("The pending fan restore marker is invalid.");
            }

            targets.Add(new PendingTarget(ParseInt(parts[0]["gpu=".Length..]), ParseUInt(parts[1]["cooler=".Length..])));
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

    private static string Format(int? value)
    {
        return value?.ToString(CultureInfo.InvariantCulture) ?? "*";
    }

    private static string Format(uint? value)
    {
        return value?.ToString(CultureInfo.InvariantCulture) ?? "*";
    }
}
