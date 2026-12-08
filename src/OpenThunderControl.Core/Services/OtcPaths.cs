namespace OpenThunderControl.Services;

public static class OtcPaths
{
    public static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenThunderControl");

    public static string InstalledExecutable => Path.Combine(InstallDirectory, "otc.exe");

    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenThunderControl");

    public static string ConfigPath => Path.Combine(DataDirectory, "config.json");

    public static string LogPath => Path.Combine(DataDirectory, "otc.log");

    public static string FailureActionSnapshotPath => Path.Combine(DataDirectory, "failure-actions.snapshot");
}
