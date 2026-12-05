namespace OpenThunderControl.Services;

internal static class FanRestorePending
{
    private static string MarkerPath => Path.Combine(OtcPaths.DataDirectory, "fan-restore.pending");

    public static bool NeedsConfirmation(uint win32ExitCode, bool pending)
    {
        return win32ExitCode == 1 || pending;
    }

    public static bool IsSet()
    {
        return File.Exists(MarkerPath);
    }

    public static void Mark()
    {
        Directory.CreateDirectory(OtcPaths.DataDirectory);
        using FileStream stream = new(
            MarkerPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 1,
            FileOptions.WriteThrough);
        stream.WriteByte(0);
        stream.Flush(flushToDisk: true);
    }

    public static void Clear()
    {
        if (File.Exists(MarkerPath))
        {
            File.Delete(MarkerPath);
        }
    }
}
