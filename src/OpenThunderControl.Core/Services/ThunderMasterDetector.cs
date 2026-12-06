using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Microsoft.Win32.SafeHandles;

using Windows.Win32;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.System.Threading;

namespace OpenThunderControl.Services;

public readonly record struct ThunderMasterProcess(uint ProcessId, string ProcessName, string? ExecutablePath);

internal readonly record struct ThunderMasterFileInfo(
    string? CompanyName,
    string? ProductName,
    string? FileDescription,
    string? OriginalFilename)
{
    public bool HasMetadata =>
        !string.IsNullOrWhiteSpace(CompanyName)
        || !string.IsNullOrWhiteSpace(ProductName)
        || !string.IsNullOrWhiteSpace(FileDescription)
        || !string.IsNullOrWhiteSpace(OriginalFilename);
}

public static class ThunderMasterDetector
{
    public const string ImageName = "ThPanel.exe";
    public const string AllowOption = "--allow-thundermaster";

    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorNoMoreFiles = 18;

    public static ThunderMasterProcess? DetectRunning()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000))
        {
            return null;
        }

        return DetectRunningWindows();
    }

    public static void EnsureNotRunning(
        bool allowThunderMaster,
        Func<ThunderMasterProcess?>? detect = null,
        bool forService = false)
    {
        if (allowThunderMaster)
        {
            return;
        }

        ThunderMasterProcess? running = (detect ?? DetectRunning)();
        if (running is null)
        {
            return;
        }

        throw new NvApiException(BlockMessage(running.Value, forService));
    }

    internal static bool IsThunderMasterProcess(string processName, ThunderMasterFileInfo? fileInfo)
    {
        if (!processName.Equals(ImageName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A matching image name with no readable version info still counts. Elevated
        // ThunderMaster in another session often cannot be opened for that check.
        if (fileInfo is not ThunderMasterFileInfo info || !info.HasMetadata)
        {
            return true;
        }

        return Contains(info.CompanyName, "Palit")
            || Contains(info.ProductName, "Thunder")
            || Contains(info.FileDescription, "Thunder")
            || Contains(info.OriginalFilename, "ThPanel");
    }

    internal static string BlockMessage(ThunderMasterProcess process, bool forService)
    {
        string pid = process.ProcessId.ToString(CultureInfo.InvariantCulture);
        string running = process.ExecutablePath is string path
            ? $"ThunderMaster is running ({ImageName}, pid {pid}, {path})."
            : $"ThunderMaster is running ({ImageName}, pid {pid}).";
        if (forService)
        {
            return $"{running} Stop it before starting the OpenThunderControl service, or pass {AllowOption} or set \"allowThunderMaster\": true in config.json.";
        }

        return $"{running} Stop it before changing fan policy, or pass {AllowOption}.";
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe ThunderMasterProcess? DetectRunningWindows()
    {
        using SafeFileHandle snapshot = PInvoke.CreateToolhelp32Snapshot_SafeHandle(
            CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS,
            0);
        if (snapshot.IsInvalid)
        {
            throw new NvApiException(
                $"Cannot enumerate processes to check whether ThunderMaster ({ImageName}) is running.");
        }

        PROCESSENTRY32W entry = new()
        {
            dwSize = (uint)sizeof(PROCESSENTRY32W)
        };
        if (!PInvoke.Process32FirstW(snapshot, ref entry))
        {
            throw new NvApiException(
                $"Cannot enumerate processes to check whether ThunderMaster ({ImageName}) is running.");
        }

        do
        {
            string name = entry.szExeFile.ToString();
            if (name.Equals(ImageName, StringComparison.OrdinalIgnoreCase))
            {
                string? path = null;
                ThunderMasterFileInfo? fileInfo = null;
                bool read = TryReadFileInfo(entry.th32ProcessID, out path, out fileInfo);
                if (!read || IsThunderMasterProcess(name, fileInfo))
                {
                    return new ThunderMasterProcess(entry.th32ProcessID, name, path);
                }
            }

            entry.dwSize = (uint)sizeof(PROCESSENTRY32W);
            if (!PInvoke.Process32NextW(snapshot, ref entry))
            {
                if (Marshal.GetLastPInvokeError() == ErrorNoMoreFiles)
                {
                    return null;
                }

                throw new NvApiException(
                    $"Cannot enumerate processes to check whether ThunderMaster ({ImageName}) is running.");
            }
        }
        while (true);
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool TryReadFileInfo(uint processId, out string? path, out ThunderMasterFileInfo? fileInfo)
    {
        path = null;
        fileInfo = null;
        using SafeFileHandle process = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            processId);
        if (process.IsInvalid)
        {
            return false;
        }

        path = QueryImagePath(process);
        if (path is null)
        {
            return false;
        }

        try
        {
            FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
            fileInfo = new ThunderMasterFileInfo(
                version.CompanyName,
                version.ProductName,
                version.FileDescription,
                version.OriginalFilename);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static string? QueryImagePath(SafeHandle process)
    {
        char[] buffer = new char[1024];
        uint size = (uint)buffer.Length;
        if (PInvoke.QueryFullProcessImageName(process, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buffer, ref size))
        {
            return new string(buffer, 0, checked((int)size));
        }

        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || size is 0 or > 32768)
        {
            return null;
        }

        buffer = new char[size];
        size = (uint)buffer.Length;
        if (!PInvoke.QueryFullProcessImageName(process, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buffer, ref size))
        {
            return null;
        }

        return new string(buffer, 0, checked((int)size));
    }

    private static bool Contains(string? value, string fragment)
    {
        return value is not null && value.Contains(fragment, StringComparison.OrdinalIgnoreCase);
    }
}
