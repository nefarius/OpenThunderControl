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

internal sealed class ThunderMasterRunningException : NvApiException
{
    public ThunderMasterRunningException(string message)
        : base(message)
    {
    }
}

internal readonly record struct ImageVolume(uint DriveType, string DevicePath);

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

public static partial class ThunderMasterDetector
{
    public const string ImageName = "ThPanel.exe";
    public const string AllowOption = "--allow-thundermaster";
    internal const uint FixedDriveType = 3;

    private const int ErrorInsufficientBuffer = 122;
    private const int MaxVolumeResolutions = 8;
    private const uint FileAttributeReparsePoint = 0x400;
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

        throw new ThunderMasterRunningException(BlockMessage(running.Value, forService));
    }

    internal static bool IsAdmissionRefusal(Exception exception)
    {
        return exception is ThunderMasterRunningException;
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

        // UNC paths, mapped drives, and other volumes that are not fixed local disks are
        // rejected before the image is opened. A false result still blocks: the caller treats
        // an unread ThPanel.exe as ThunderMaster.
        if (!IsFixedLocalImagePath(path))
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

    internal static bool IsFixedLocalImagePath(string path)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 0, 6000))
        {
            return false;
        }

        return VolumeAllowsVersionInfo(path, QueryDrive, ComponentIsReparse, ResolveVolumePath);
    }

    internal static bool VolumeAllowsVersionInfo(
        string path,
        Func<string, ImageVolume?> queryVolume,
        Func<string, bool>? componentIsReparse = null,
        Func<string, string?>? resolveVolumePath = null)
    {
        ArgumentNullException.ThrowIfNull(queryVolume);
        return VolumeAllowsVersionInfo(path, queryVolume, componentIsReparse, resolveVolumePath, 0);
    }

    private static bool VolumeAllowsVersionInfo(
        string path,
        Func<string, ImageVolume?> queryVolume,
        Func<string, bool>? componentIsReparse,
        Func<string, string?>? resolveVolumePath,
        int depth)
    {
        if (depth > MaxVolumeResolutions || !TryNormalizeImagePath(path, out string normalized))
        {
            return false;
        }

        ImageVolume? volume = queryVolume(normalized);
        if (volume is not ImageVolume found || IsNetworkDevice(found.DevicePath))
        {
            return false;
        }

        if (TryGetSubstTarget(found.DevicePath, out string substRoot))
        {
            string relative = normalized.Length > 3 ? normalized[3..] : string.Empty;
            return VolumeAllowsVersionInfo(
                JoinWin32(substRoot, relative),
                queryVolume,
                componentIsReparse,
                resolveVolumePath,
                depth + 1);
        }

        if (found.DriveType != FixedDriveType || !IsLocalDiskDevice(found.DevicePath))
        {
            return false;
        }

        if (componentIsReparse is not null && AnyComponentIsReparse(normalized, componentIsReparse))
        {
            return false;
        }

        if (resolveVolumePath is null)
        {
            return true;
        }

        return IsDriveRoot(resolveVolumePath(normalized), normalized);
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static ImageVolume? QueryDrive(string path)
    {
        if (path.Length < 3)
        {
            return null;
        }

        string drive = path[..2];
        if (!TryQueryDosDevice(drive, out string device))
        {
            return null;
        }

        // Mapped drives and subst targets are classified from the DOS device, without GetDriveType.
        if (IsNetworkDevice(device) || TryGetSubstTarget(device, out _))
        {
            return new ImageVolume(0, device);
        }

        return new ImageVolume(DriveTypeOf(path[..3]), device);
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static string? ResolveVolumePath(string path)
    {
        return QueryVolumePath(path);
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static bool ComponentIsReparse(string path)
    {
        if (!TryFindAttributes(path, out uint attributes))
        {
            return true;
        }

        return (attributes & FileAttributeReparsePoint) != 0;
    }

    private static bool TryNormalizeImagePath(string path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string text = path.Trim();
        if (HasUncPrefix(text))
        {
            return false;
        }

        if (text.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..];
            if (text.StartsWith("UNC\\", StringComparison.OrdinalIgnoreCase) || HasUncPrefix(text))
            {
                return false;
            }
        }

        text = text.Replace('/', '\\');
        if (HasUncPrefix(text)
            || text.Length < 4
            || !char.IsAsciiLetter(text[0])
            || text[1] != ':'
            || text[2] != '\\'
            || text.Contains('*', StringComparison.Ordinal)
            || text.Contains('?', StringComparison.Ordinal)
            || text.IndexOf(':', 2) >= 0)
        {
            return false;
        }

        int start = 3;
        while (start <= text.Length)
        {
            int next = text.IndexOf('\\', start);
            if (next < 0)
            {
                next = text.Length;
            }

            if (next == start)
            {
                return false;
            }

            string segment = text[start..next];
            if (segment is "." or "..")
            {
                return false;
            }

            if (next == text.Length)
            {
                break;
            }

            start = next + 1;
        }

        normalized = text;
        return true;
    }

    private static bool HasUncPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return path.Length >= 2
            && ((path[0] == '\\' && path[1] == '\\') || (path[0] == '/' && path[1] == '/'));
    }

    private static bool IsNetworkDevice(string device)
    {
        return device.StartsWith(@"\Device\LanmanRedirector", StringComparison.OrdinalIgnoreCase)
            || device.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase)
            || device.StartsWith(@"\Device\Dfs", StringComparison.OrdinalIgnoreCase)
            || device.StartsWith(@"\Device\WinDfs", StringComparison.OrdinalIgnoreCase)
            || device.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)
            || device.StartsWith(@"\DosDevices\UNC\", StringComparison.OrdinalIgnoreCase)
            || HasUncPrefix(device);
    }

    private static bool IsLocalDiskDevice(string device)
    {
        return device.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetSubstTarget(string device, out string target)
    {
        target = string.Empty;
        string? rest = null;
        if (device.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
        {
            rest = device[4..];
        }
        else if (device.StartsWith(@"\DosDevices\", StringComparison.OrdinalIgnoreCase))
        {
            rest = device[@"\DosDevices\".Length..];
        }

        if (rest is null || rest.Length < 2 || !char.IsAsciiLetter(rest[0]) || rest[1] != ':')
        {
            return false;
        }

        if (rest.StartsWith("UNC\\", StringComparison.OrdinalIgnoreCase) || HasUncPrefix(rest))
        {
            return false;
        }

        if (rest.Length == 2)
        {
            rest += "\\";
        }

        target = rest;
        return true;
    }

    private static string JoinWin32(string root, string relative)
    {
        string trimmed = relative.TrimStart('\\');
        if (trimmed.Length == 0)
        {
            return root;
        }

        if (root.EndsWith('\\'))
        {
            return root + trimmed;
        }

        return root + "\\" + trimmed;
    }

    private static bool AnyComponentIsReparse(string path, Func<string, bool> componentIsReparse)
    {
        int index = 3;
        while (index < path.Length)
        {
            int next = path.IndexOf('\\', index);
            if (next < 0)
            {
                next = path.Length;
            }

            if (next == index || componentIsReparse(path[..next]))
            {
                return true;
            }

            index = next + 1;
        }

        return false;
    }

    private static bool IsDriveRoot(string? volume, string normalizedPath)
    {
        return volume is not null
            && volume.Equals(normalizedPath[..3], StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe bool TryQueryDosDevice(string drive, out string device)
    {
        device = string.Empty;
        char* buffer = stackalloc char[1024];
        fixed (char* name = drive)
        {
            uint written = QueryDosDeviceW(name, buffer, 1024);
            if (written == 0)
            {
                if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
                {
                    return false;
                }

                char[] heap = new char[32768];
                fixed (char* heapBuffer = heap)
                {
                    written = QueryDosDeviceW(name, heapBuffer, (uint)heap.Length);
                    if (written == 0)
                    {
                        return false;
                    }

                    device = FirstString(heapBuffer, (int)Math.Min(written, (uint)heap.Length));
                    return device.Length > 0;
                }
            }

            device = FirstString(buffer, (int)Math.Min(written, 1024));
            return device.Length > 0;
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe string? QueryVolumePath(string path)
    {
        char* buffer = stackalloc char[1024];
        fixed (char* name = path)
        {
            if (GetVolumePathNameW(name, buffer, 1024) == 0)
            {
                char[] heap = new char[32768];
                fixed (char* heapBuffer = heap)
                {
                    if (GetVolumePathNameW(name, heapBuffer, (uint)heap.Length) == 0)
                    {
                        return null;
                    }

                    string longVolume = FirstString(heapBuffer, heap.Length);
                    return longVolume.Length == 0 ? null : longVolume;
                }
            }

            string volume = FirstString(buffer, 1024);
            return volume.Length == 0 ? null : volume;
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe uint DriveTypeOf(string root)
    {
        fixed (char* name = root)
        {
            return GetDriveTypeW(name);
        }
    }

    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe bool TryFindAttributes(string path, out uint attributes)
    {
        attributes = 0;
        Win32FindData data = default;
        fixed (char* name = path)
        {
            nint handle = FindFirstFileW(name, &data);
            if (handle == 0 || handle == -1)
            {
                return false;
            }

            _ = FindClose(handle);
        }

        attributes = data.FileAttributes;
        return true;
    }

    private static unsafe string FirstString(char* buffer, int count)
    {
        int length = 0;
        while (length < count && buffer[length] != '\0')
        {
            length++;
        }

        return length == 0 ? string.Empty : new string(buffer, 0, length);
    }

    [LibraryImport("KERNEL32.dll", EntryPoint = "GetDriveTypeW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe partial uint GetDriveTypeW(char* rootPath);

    [LibraryImport("KERNEL32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe partial int GetVolumePathNameW(char* fileName, char* volumePath, uint bufferLength);

    [LibraryImport("KERNEL32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe partial uint QueryDosDeviceW(char* deviceName, char* targetPath, uint bufferLength);

    [LibraryImport("KERNEL32.dll", EntryPoint = "FindFirstFileW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows6.0.6000")]
    private static unsafe partial nint FindFirstFileW(char* fileName, Win32FindData* data);

    [LibraryImport("KERNEL32.dll", EntryPoint = "FindClose")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows6.0.6000")]
    private static partial int FindClose(nint handle);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private unsafe struct Win32FindData
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    private static bool Contains(string? value, string fragment)
    {
        return value is not null && value.Contains(fragment, StringComparison.OrdinalIgnoreCase);
    }
}
