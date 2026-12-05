using System.Globalization;

namespace OpenThunderControl.Services;

internal readonly record struct PendingTarget(int? GpuIndex, uint? CoolerId);

internal enum MarkerStatus
{
    Absent,
    Present,
    Unknown
}

internal readonly record struct MarkerRead(MarkerStatus Status, IReadOnlyList<PendingTarget> Targets);

internal static class FanRestorePending
{
    private static string MarkerPath => Path.Combine(OtcPaths.DataDirectory, "fan-restore.pending");

    public static bool NeedsConfirmation(uint win32ExitCode, bool pending)
    {
        return win32ExitCode == 1 || pending;
    }

    public static MarkerRead Read()
    {
        return Read(MarkerPath);
    }

    public static void Mark(int? gpuIndex, uint? coolerId)
    {
        Mark(MarkerPath, gpuIndex, coolerId);
    }

    public static void Clear()
    {
        Clear(MarkerPath);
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
        MarkerRead current = Read(markerPath);
        if (current.Status == MarkerStatus.Unknown)
        {
            throw new IOException("The pending fan restore marker could not be read.");
        }

        List<PendingTarget> targets = [.. current.Targets];
        PendingTarget added = new(gpuIndex, coolerId);
        if (!targets.Contains(added))
        {
            targets.Add(added);
        }

        string? directory = Path.GetDirectoryName(markerPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temp = markerPath + ".tmp";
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
                foreach (PendingTarget target in targets)
                {
                    writer.Write("gpu=");
                    writer.Write(Format(target.GpuIndex));
                    writer.Write(" cooler=");
                    writer.WriteLine(Format(target.CoolerId));
                }

                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, markerPath, overwrite: true);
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
                // The original marker is unchanged. A leftover temp file is not the marker.
            }

            throw;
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
