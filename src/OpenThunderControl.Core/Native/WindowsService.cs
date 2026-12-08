using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

using OpenThunderControl.Models;
using OpenThunderControl.Services;

using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Services;

namespace OpenThunderControl.Native;

[SupportedOSPlatform("windows5.1.2600")]
public static partial class WindowsServiceManager
{
    public const string ServiceName = "OpenThunderControl";
    public const string DisplayName = "OpenThunderControl Fan Controller";

    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceNoChange = 0xFFFFFFFFu;
    private const int RecoveryQuietSeconds = 30;
    private const string UnconfirmedAutomaticControl =
        "The OpenThunderControl service stopped before automatic fan control was confirmed. Run 'otc auto' and retry. If ThunderMaster is running, stop it before running 'otc auto', or run 'otc auto --allow-thundermaster'; the flag does not bypass the fan-writer lock.";

    private const int ErrorInsufficientBuffer = 122;
    private const int MaxFailureQueryBytes = 64 * 1024;
    internal const int MaxFailureActions = 1024;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceExists = 1073;
    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorInvalidServiceControl = 1052;
    private const int ErrorServiceCannotAcceptCtrl = 1061;
    private const uint ServiceControlStop = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActionsFlag
    {
        public int fFailureActionsOnNonCrashFailures;
    }

    public static void Install(string? seedConfigPath, bool start, bool resetConfig, bool allowThunderMaster = false)
    {
        RequireElevated();
        if (!string.IsNullOrWhiteSpace(seedConfigPath) && !File.Exists(seedConfigPath))
        {
            throw new FileNotFoundException($"Service config '{seedConfigPath}' was not found.", seedConfigPath);
        }

        if (ExistingConfigIsUntrusted() && !resetConfig)
        {
            throw new NvApiException(
                "The OpenThunderControl config is not limited to SYSTEM and Administrators. Run 'otc service install --reset-config' or give SYSTEM and Administrators ownership and the only write access.");
        }

        if (start)
        {
            ThunderMasterDetector.EnsureNotRunning(
                InstallAllowsThunderMaster(seedConfigPath, resetConfig, allowThunderMaster),
                forService: true);
        }

        WithServiceControl(() =>
        {
            EnsureNotInstalled();
            string binary = InstallBinary();
            string image = $"\"{binary}\" service run --config \"{OtcPaths.ConfigPath}\"";

            unsafe
            {
                using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerAllAccess);
                using CloseServiceHandleSafeHandle service = Create(manager, image);
                try
                {
                    Configure(service);
                    SeedConfig(seedConfigPath, resetConfig);
                    if (start)
                    {
                        Start(service, allowThunderMaster);
                    }
                }
                catch
                {
                    TryDelete(service);
                    throw;
                }
            }
        });
    }

    public static void Uninstall(bool purge)
    {
        RequireElevated();
        WithServiceControl(() =>
        {
            bool registrationMissing = false;
            bool keepUnverified = false;
            unsafe
            {
                using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerAllAccess);
                using CloseServiceHandleSafeHandle service = Open(manager, ServiceAllAccess, missingOk: true);
                if (!service.IsInvalid)
                {
                    SERVICE_START_TYPE previous = ReadStartType(service);
                    SetStartType(service, SERVICE_START_TYPE.SERVICE_DISABLED);
                    bool removed = false;
                    try
                    {
                        StopAndWait(service);
                        if (!PInvoke.DeleteService(service))
                        {
                            int error = Marshal.GetLastPInvokeError();
                            if (error != 1072)
                            {
                                throw new Win32Exception(error);
                            }
                        }

                        removed = true;
                    }
                    finally
                    {
                        if (!removed)
                        {
                            RestoreStartType(service, previous);
                        }
                    }
                }
                else
                {
                    registrationMissing = true;
                    MarkerStatus pending = FanRestorePending.Read().Status;
                    if (pending != MarkerStatus.Absent)
                    {
                        // A marker or an unreadable marker is still an observed obligation.
                        // Exit code 1 keeps a missing registration from looking like success.
                        EnsurePendingRestoreSettled(1);
                    }
                    else
                    {
                        // No worker exit code was observed. Continue uninstall and leave
                        // fan-restore.unverified in place. Purge must not delete that file.
                        try
                        {
                            FanRestorePending.RequireReadableMarkerlessRecords();
                        }
                        catch (IOException ex)
                        {
                            throw new NvApiException(
                                ex.Message.Contains("confirmation", StringComparison.Ordinal)
                                    ? "Fan restoration could not be verified because the confirmation record could not be read."
                                    : "Fan restoration could not be verified because the unverified-restore record could not be read.");
                        }

                        keepUnverified = FanRestorePending.PurgeKeepsMarkerlessUnverified(
                            registrationMissing,
                            pending,
                            FanRestorePending.ReadUnverified());
                    }
                }
            }

            RemoveInstalledBinary();
            TryDeleteFailureSnapshot();
            if (purge)
            {
                FanRestorePending.DeleteDataDirectory(OtcPaths.DataDirectory, keepUnverified);
            }
        });
    }

    public static void Start(bool allowThunderMaster = false)
    {
        RequireElevated();
        unsafe
        {
            using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
            using CloseServiceHandleSafeHandle service = Open(
                manager,
                ServiceStart | ServiceQueryStatus,
                missingOk: false);
            SERVICE_STATUS_CURRENT_STATE state = ReadProcess(service).dwCurrentState;
            if (state is SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING
                or SERVICE_STATUS_CURRENT_STATE.SERVICE_START_PENDING)
            {
                return;
            }

            bool allowed = allowThunderMaster || SavedConfigAllowsThunderMaster();
            ThunderMasterDetector.EnsureNotRunning(allowed, forService: true);
            Start(service, allowThunderMaster);
        }
    }

    public static void Stop()
    {
        RequireElevated();
        WithServiceControl(() =>
        {
            unsafe
            {
                using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
                using CloseServiceHandleSafeHandle service = Open(
                    manager,
                    ServiceStop | ServiceQueryStatus | ServiceQueryConfig | ServiceChangeConfig,
                    missingOk: false);
                SERVICE_START_TYPE previous = ReadStartType(service);
                SetStartType(service, SERVICE_START_TYPE.SERVICE_DISABLED);
                try
                {
                    StopAndWait(service);
                }
                finally
                {
                    RestoreStartType(service, previous);
                }
            }
        });
    }

    public static ServiceStatusReport Status()
    {
        RequireWindows();
        unsafe
        {
            using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
            using CloseServiceHandleSafeHandle service = Open(manager, ServiceQueryStatus | ServiceQueryConfig, missingOk: true);
            if (service.IsInvalid)
            {
                return Paths("missing", null);
            }

            return Paths(ReadState(service), ReadBinaryPath(service));
        }
    }

    private static ServiceStatusReport Paths(string state, string? binary) => new()
    {
        State = state,
        BinaryPath = binary,
        ConfigPath = OtcPaths.ConfigPath,
        LogPath = OtcPaths.LogPath
    };

    private static unsafe CloseServiceHandleSafeHandle OpenManager(uint access)
    {
        CloseServiceHandleSafeHandle handle = PInvoke.OpenSCManager(null, null, access);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == ErrorAccessDenied)
            {
                throw new NvApiException("Access denied opening the Service Control Manager. Run otc from an elevated process.");
            }

            throw new Win32Exception(error);
        }

        return handle;
    }

    private static unsafe CloseServiceHandleSafeHandle Create(CloseServiceHandleSafeHandle manager, string imagePath)
    {
        CloseServiceHandleSafeHandle service = PInvoke.CreateService(
            manager,
            ServiceName,
            DisplayName,
            ServiceAllAccess,
            ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS,
            SERVICE_START_TYPE.SERVICE_AUTO_START,
            SERVICE_ERROR.SERVICE_ERROR_NORMAL,
            imagePath,
            null,
            null,
            null,
            null);
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == ErrorServiceExists)
            {
                throw new NvApiException($"Service '{ServiceName}' is already installed. Uninstall it before installing again.");
            }

            throw new Win32Exception(error);
        }

        return service;
    }

    private static unsafe void Configure(CloseServiceHandleSafeHandle service)
    {
        SERVICE_DELAYED_AUTO_START_INFO delayed = new() { fDelayedAutostart = true };
        if (!PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, &delayed))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        fixed (char* description = "Keeps an NVIDIA GPU on the OpenThunderControl fan curve and restores automatic control when the service stops.")
        {
            SERVICE_DESCRIPTIONW info = new() { lpDescription = new PWSTR(description) };
            if (!PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_DESCRIPTION, &info))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }

        WriteFailureActions(service, BuiltInRestartActions());

        ServiceFailureActionsFlag failureFlag = new() { fFailureActionsOnNonCrashFailures = 1 };
        if (!PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, &failureFlag))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    internal readonly record struct FailureAction(uint Type, uint Delay);

    internal sealed record FailureActionSnapshot(uint ResetPeriod, string? RebootMessage, string? Command, FailureAction[] Actions);

    internal static uint FailureRecoveryAccess(bool writingRestart)
    {
        return writingRestart ? ServiceChangeConfig | ServiceStart : ServiceChangeConfig;
    }

    internal static bool FailureActionsLaunchAgain(ReadOnlySpan<FailureAction> actions)
    {
        foreach (FailureAction action in actions)
        {
            if (action.Type == (uint)SC_ACTION_TYPE.SC_ACTION_RESTART)
            {
                return true;
            }
        }

        return false;
    }

    private const string RecoveryGateName = @"Global\OpenThunderControl.RecoveryGate";

    private static Mutex OpenRecoveryGate()
    {
        const MutexRights sharedRights = MutexRights.Synchronize | MutexRights.Modify;
        MutexSecurity security = new();
        foreach (WellKnownSidType principal in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(principal, null),
                MutexRights.FullControl,
                AccessControlType.Allow));
        }

        try
        {
            return MutexAcl.Create(false, RecoveryGateName, out _, security);
        }
        catch (UnauthorizedAccessException)
        {
            // Create asks for full control; an existing gate may only grant the shared rights.
            return MutexAcl.OpenExisting(RecoveryGateName, sharedRights);
        }
        catch (WaitHandleCannotBeOpenedException ex)
        {
            // Another kind of object owns the name. Report it as a recovery failure, not a crash.
            throw new NvApiException("The service recovery gate name is held by a different kind of object.", ex);
        }
    }

    /// <summary>
    /// Serializes holding and restoring the recovery policy across the worker, the release
    /// helper, and later launches, so a stale helper cannot act on a newer hold's snapshot.
    /// </summary>
    private static T WithRecoveryGate<T>(Func<T> action)
    {
        using Mutex gate = OpenRecoveryGate();
        bool held;
        try
        {
            held = gate.WaitOne(TimeSpan.FromSeconds(10));
        }
        catch (AbandonedMutexException)
        {
            // The previous owner died; the gate is ours now.
            held = true;
        }

        if (!held)
        {
            throw new NvApiException("Timed out waiting for the service recovery gate.");
        }

        try
        {
            return action();
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    internal static string? TryHoldFailureRecovery()
    {
        RequireWindows();
        return WithRecoveryGate(HoldFailureRecoveryCore);
    }

    private static string? HoldFailureRecoveryCore()
    {
        unsafe
        {
            using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
            using CloseServiceHandleSafeHandle query = Open(manager, ServiceQueryConfig, missingOk: false);
            FailureActionSnapshot snapshot = ReadFailureActions(query);
            if (!FailureActionsLaunchAgain(snapshot.Actions))
            {
                return null;
            }

            string holdId = Guid.NewGuid().ToString("N");
            WriteFailureSnapshot(snapshot, holdId);
            try
            {
                // An edit made while the snapshot was being saved would otherwise be overwritten
                // by the suppression below and later "restored" to the older policy.
                FailureActionSnapshot current = ReadFailureActions(query);
                if (!FailureActionsEqual(snapshot, current))
                {
                    snapshot = current;
                    if (!FailureActionsLaunchAgain(snapshot.Actions))
                    {
                        TryDeleteFailureSnapshot();
                        return null;
                    }

                    WriteFailureSnapshot(snapshot, holdId);
                }

                using CloseServiceHandleSafeHandle service = Open(manager, FailureRecoveryAccess(writingRestart: false), missingOk: false);
                WriteFailureActions(service, Suppressed(snapshot));
            }
            catch
            {
                TryDeleteFailureSnapshot();
                throw;
            }

            return holdId;
        }
    }

    internal static void RestoreFailureRecovery(FailureActionSnapshot snapshot)
    {
        RequireWindows();
        unsafe
        {
            using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
            using CloseServiceHandleSafeHandle service = Open(
                manager,
                FailureRecoveryAccess(writingRestart: true),
                missingOk: false);
            WriteFailureActions(service, snapshot);
        }
    }

    internal static void RestoreHeldFailureRecovery(string? expectedHoldId = null)
    {
        WithRecoveryGate(() =>
        {
            RestoreHeldFailureRecoveryCore(expectedHoldId);
            return true;
        });
    }

    private static void RestoreHeldFailureRecoveryCore(string? expectedHoldId)
    {
        string path = OtcPaths.FailureActionSnapshotPath;
        if (!File.Exists(path))
        {
            return;
        }

        if (AllowsUntrustedWrite(path, directory: false)
            || AllowsUntrustedWrite(OtcPaths.DataDirectory, directory: true))
        {
            throw new NvApiException(
                "The saved service recovery actions are not limited to SYSTEM and Administrators.");
        }

        string text = File.ReadAllText(path);
        if (expectedHoldId is not null && !string.Equals(ParseHoldId(text), expectedHoldId, StringComparison.Ordinal))
        {
            // A newer refusal replaced this hold. Its own release process applies it after that stop.
            return;
        }

        FailureActionSnapshot snapshot = ParseFailureActions(text);
        if (!HeldRecoveryStillMatches(snapshot, ReadCurrentFailureActions()))
        {
            TryDeleteFailureSnapshot();
            return;
        }

        RestoreFailureRecovery(snapshot);
        TryDeleteFailureSnapshot();
    }

    internal static bool HeldRecoveryStillMatches(FailureActionSnapshot saved, FailureActionSnapshot live)
    {
        return FailureActionsEqual(Suppressed(saved), live);
    }

    public static void ReleaseHeldFailureRecovery(string? holdId)
    {
        RequireWindows();
        RollingFileLogger logger = new(OtcPaths.LogPath);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                // A null state is a failed status query: retry until the deadline. A missing
                // registration will not come back, so stop and release the installed image.
                string? state = TryReadStateName();
                if (state == MissingState)
                {
                    LogRelease(logger, "The held recovery actions were not restored because the service is no longer registered.");
                    return;
                }

                if (state == "stopped")
                {
                    RestoreHeldFailureRecovery(holdId);
                    return;
                }

                Thread.Sleep(200);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or NvApiException or IOException or UnauthorizedAccessException or FormatException)
        {
            LogRelease(logger, $"The held recovery actions could not be restored ({ex.Message}).");
            throw;
        }

        LogRelease(logger, "The held recovery actions were not restored because the service did not report stopped within 30 seconds.");
    }

    private static void LogRelease(RollingFileLogger logger, string message)
    {
        try
        {
            logger.Write(message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void StartRecoveryRelease(string holdId)
    {
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("The service executable path is not available.");
        }

        ProcessStartInfo start = new()
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("service");
        start.ArgumentList.Add("release-recovery");
        start.ArgumentList.Add("--hold");
        start.ArgumentList.Add(holdId);
        using Process process = Process.Start(start)
            ?? throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal static string? ParseHoldId(string text)
    {
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length < 5
            || !int.TryParse(lines[4], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
            || count is < 0 or > MaxFailureActions
            || lines.Length <= 5 + count)
        {
            return null;
        }

        string id = lines[5 + count].Trim();
        return id.Length == 0 ? null : id;
    }

    internal static string FormatFailureActions(FailureActionSnapshot snapshot, string? holdId = null)
    {
        if (snapshot.Actions.Length > MaxFailureActions)
        {
            throw new InvalidOperationException(
                $"A service recovery policy cannot contain more than {MaxFailureActions} actions.");
        }

        StringBuilder text = new();
        text.Append("1\n");
        text.Append(snapshot.ResetPeriod.ToString(CultureInfo.InvariantCulture));
        text.Append('\n');
        text.Append(EncodeFailureText(snapshot.RebootMessage));
        text.Append('\n');
        text.Append(EncodeFailureText(snapshot.Command));
        text.Append('\n');
        text.Append(snapshot.Actions.Length.ToString(CultureInfo.InvariantCulture));
        text.Append('\n');
        foreach (FailureAction action in snapshot.Actions)
        {
            if (action.Type > 3)
            {
                throw new InvalidOperationException("A service recovery action type is not recognized.");
            }

            text.Append(action.Type.ToString(CultureInfo.InvariantCulture));
            text.Append(' ');
            text.Append(action.Delay.ToString(CultureInfo.InvariantCulture));
            text.Append('\n');
        }

        if (holdId is not null)
        {
            text.Append(holdId);
            text.Append('\n');
        }

        return text.ToString();
    }

    internal static FailureActionSnapshot ParseFailureActions(string text)
    {
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length < 5 || lines[0] != "1")
        {
            throw new FormatException("The saved service recovery actions are not readable.");
        }

        if (!uint.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint resetPeriod)
            || !int.TryParse(lines[4], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
            || count is < 0 or > MaxFailureActions
            || lines.Length < 5 + count)
        {
            throw new FormatException("The saved service recovery actions are not readable.");
        }

        FailureAction[] actions = new FailureAction[count];
        for (int i = 0; i < count; i++)
        {
            string[] parts = lines[5 + i].Split(' ', 2);
            if (parts.Length != 2
                || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint type)
                || type > 3
                || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint delay))
            {
                throw new FormatException("The saved service recovery actions are not readable.");
            }

            actions[i] = new FailureAction(type, delay);
        }

        return new FailureActionSnapshot(resetPeriod, DecodeFailureText(lines[2]), DecodeFailureText(lines[3]), actions);
    }

    private static void WriteFailureSnapshot(FailureActionSnapshot snapshot, string holdId)
    {
        Directory.CreateDirectory(OtcPaths.DataDirectory);
        GrantAdministratorsAndSystem(OtcPaths.DataDirectory, directory: true);
        string path = OtcPaths.FailureActionSnapshotPath;
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, FormatFailureActions(snapshot, holdId), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        GrantAdministratorsAndSystem(temporary, directory: false);
        File.Move(temporary, path, overwrite: true);
        GrantAdministratorsAndSystem(path, directory: false);
    }

    internal static void TryDeleteFailureSnapshot()
    {
        try
        {
            File.Delete(OtcPaths.FailureActionSnapshotPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string EncodeFailureText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "-";
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    private static string? DecodeFailureText(string value)
    {
        if (value == "-")
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException ex)
        {
            throw new FormatException("The saved service recovery actions are not readable.", ex);
        }
    }

    private static FailureActionSnapshot Suppressed(FailureActionSnapshot snapshot)
    {
        FailureAction[] actions = new FailureAction[snapshot.Actions.Length];
        for (int i = 0; i < actions.Length; i++)
        {
            // Only restarts are held. An operator's run-command or reboot action stays as configured.
            FailureAction action = snapshot.Actions[i];
            actions[i] = action.Type == (uint)SC_ACTION_TYPE.SC_ACTION_RESTART
                ? new FailureAction((uint)SC_ACTION_TYPE.SC_ACTION_NONE, 0)
                : action;
        }

        // A null string pointer tells the SCM to leave the stored string unchanged, so the
        // suppressed policy keeps the command and reboot message it already has.
        return snapshot with { Actions = actions };
    }

    private static FailureActionSnapshot ReadCurrentFailureActions()
    {
        unsafe
        {
            using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
            using CloseServiceHandleSafeHandle service = Open(manager, ServiceQueryConfig, missingOk: false);
            return ReadFailureActions(service);
        }
    }

    private static bool FailureActionsEqual(FailureActionSnapshot left, FailureActionSnapshot right)
    {
        if (left.ResetPeriod != right.ResetPeriod
            || !string.Equals(left.RebootMessage ?? "", right.RebootMessage ?? "", StringComparison.Ordinal)
            || !string.Equals(left.Command ?? "", right.Command ?? "", StringComparison.Ordinal)
            || left.Actions.Length != right.Actions.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Actions.Length; i++)
        {
            if (left.Actions[i] != right.Actions[i])
            {
                return false;
            }
        }

        return true;
    }

    private static unsafe FailureActionSnapshot ReadFailureActions(CloseServiceHandleSafeHandle service)
    {
        if (!QueryFailureActionSize(service, out uint needed)
            && Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        if (needed < (uint)sizeof(SERVICE_FAILURE_ACTIONSW) || needed > MaxFailureQueryBytes)
        {
            throw new Win32Exception(ErrorInsufficientBuffer);
        }

        byte[] buffer = new byte[needed];
        // The returned structure holds pointers into this buffer, so the buffer stays
        // pinned from the query through decoding.
        fixed (byte* data = buffer)
        {
            if (!PInvoke.QueryServiceConfig2W(
                    service,
                    SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS,
                    data,
                    needed,
                    out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            SERVICE_FAILURE_ACTIONSW* failure = (SERVICE_FAILURE_ACTIONSW*)data;
            byte* end = data + needed;
            if (failure->cActions > MaxFailureActions)
            {
                throw new Win32Exception(ErrorInsufficientBuffer);
            }

            FailureAction[] actions = new FailureAction[failure->cActions];
            if (failure->cActions > 0)
            {
                if (failure->lpsaActions is null)
                {
                    throw new Win32Exception(ErrorInsufficientBuffer);
                }

                byte* actionBytes = (byte*)failure->lpsaActions;
                ulong actionSize = (ulong)failure->cActions * (ulong)sizeof(SC_ACTION);
                if (actionBytes < data || actionBytes > end || actionSize > (ulong)(end - actionBytes))
                {
                    throw new Win32Exception(ErrorInsufficientBuffer);
                }

                for (uint i = 0; i < failure->cActions; i++)
                {
                    SC_ACTION action = failure->lpsaActions[i];
                    actions[i] = new FailureAction((uint)action.Type, action.Delay);
                }
            }

            return new FailureActionSnapshot(
                failure->dwResetPeriod,
                ReadBufferString(data, end, failure->lpRebootMsg),
                ReadBufferString(data, end, failure->lpCommand),
                actions);
        }
    }

    private static unsafe bool QueryFailureActionSize(CloseServiceHandleSafeHandle service, out uint needed)
    {
        return PInvoke.QueryServiceConfig2W(
            service,
            SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS,
            null,
            0,
            out needed);
    }

    private static unsafe string? ReadBufferString(byte* start, byte* end, PWSTR value)
    {
        if (value.Value is null)
        {
            return null;
        }

        byte* pointer = (byte*)value.Value;
        if (pointer < start || pointer > end - sizeof(char))
        {
            throw new Win32Exception(ErrorInsufficientBuffer);
        }

        char* text = (char*)pointer;
        int maxChars = (int)((end - pointer) / sizeof(char));
        int chars = 0;
        while (chars < maxChars && text[chars] != '\0')
        {
            chars++;
        }

        if (chars == maxChars)
        {
            throw new Win32Exception(ErrorInsufficientBuffer);
        }

        return chars == 0 ? null : new string(text, 0, chars);
    }

    private static FailureActionSnapshot BuiltInRestartActions()
    {
        return new FailureActionSnapshot(
            24 * 60 * 60,
            null,
            null,
            [
                new FailureAction((uint)SC_ACTION_TYPE.SC_ACTION_RESTART, 5000),
                new FailureAction((uint)SC_ACTION_TYPE.SC_ACTION_RESTART, 15000),
                new FailureAction((uint)SC_ACTION_TYPE.SC_ACTION_RESTART, 30000)
            ]);
    }

    private static unsafe void WriteFailureActions(CloseServiceHandleSafeHandle service, FailureActionSnapshot snapshot)
    {
        int count = snapshot.Actions.Length;
        SC_ACTION[] actions = new SC_ACTION[count == 0 ? 1 : count];
        for (int i = 0; i < count; i++)
        {
            actions[i] = new SC_ACTION
            {
                Type = (SC_ACTION_TYPE)snapshot.Actions[i].Type,
                Delay = snapshot.Actions[i].Delay
            };
        }

        bool needsShutdown = false;
        foreach (FailureAction action in snapshot.Actions)
        {
            needsShutdown |= action.Type == (uint)SC_ACTION_TYPE.SC_ACTION_REBOOT;
        }

        // Writing a reboot action requires SeShutdownPrivilege. Enable it for the write and put
        // the token back as it was.
        using PrivilegeScope shutdown = needsShutdown ? PrivilegeScope.Enable("SeShutdownPrivilege") : default;
        fixed (SC_ACTION* actionPointer = actions)
        fixed (char* reboot = snapshot.RebootMessage)
        fixed (char* command = snapshot.Command)
        {
            SERVICE_FAILURE_ACTIONSW failure = new()
            {
                dwResetPeriod = snapshot.ResetPeriod,
                lpRebootMsg = reboot is null ? default : new PWSTR(reboot),
                lpCommand = command is null ? default : new PWSTR(command),
                cActions = (uint)count,
                lpsaActions = count == 0 ? null : actionPointer
            };
            if (!PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS, &failure))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
    }

    private static unsafe void Start(CloseServiceHandleSafeHandle service, bool allowThunderMaster)
    {
        ReadOnlySpan<string> arguments = allowThunderMaster
            ? [ServiceName, ThunderMasterDetector.AllowOption]
            : ReadOnlySpan<string>.Empty;
        CaptureMarkerlessExitObligation();
        if (!PInvoke.StartService(service, arguments))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 1056)
            {
                return;
            }

            throw new Win32Exception(error);
        }
    }

    [LibraryImport("ADVAPI32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("ADVAPI32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int LookupPrivilegeValue(string? systemName, string name, out long luid);

    [LibraryImport("ADVAPI32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int AdjustTokenPrivileges(
        nint tokenHandle,
        int disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        nint previousState,
        nint returnLength);

    [LibraryImport("KERNEL32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("KERNEL32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public uint LuidLow;
        public int LuidHigh;
        public uint Attributes;
    }

    private readonly struct PrivilegeScope : IDisposable
    {
        private const uint TokenAdjustPrivileges = 0x20;
        private const uint TokenQuery = 0x8;
        private const uint PrivilegeEnabled = 0x2;
        private const int ErrorNotAllAssigned = 1300;
        private readonly nint token;
        private readonly TokenPrivileges previous;
        private readonly bool changed;

        private PrivilegeScope(nint token, TokenPrivileges previous, bool changed)
        {
            this.token = token;
            this.previous = previous;
            this.changed = changed;
        }

        public static PrivilegeScope Enable(string name)
        {
            if (OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out nint token) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            try
            {
                if (LookupPrivilegeValue(null, name, out long luid) == 0)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                TokenPrivileges request = new()
                {
                    PrivilegeCount = 1,
                    LuidLow = unchecked((uint)luid),
                    LuidHigh = (int)(luid >> 32),
                    Attributes = PrivilegeEnabled
                };
                TokenPrivileges before = default;
                nint size = Marshal.AllocHGlobal(sizeof(uint));
                nint beforeBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<TokenPrivileges>());
                try
                {
                    int ok = AdjustTokenPrivileges(token, 0, ref request, (uint)Marshal.SizeOf<TokenPrivileges>(), beforeBuffer, size);
                    int error = Marshal.GetLastPInvokeError();
                    if (ok == 0 || error == ErrorNotAllAssigned)
                    {
                        throw new Win32Exception(error == 0 ? ErrorNotAllAssigned : error);
                    }

                    before = Marshal.PtrToStructure<TokenPrivileges>(beforeBuffer);
                }
                finally
                {
                    Marshal.FreeHGlobal(size);
                    Marshal.FreeHGlobal(beforeBuffer);
                }

                // A zero count means the privilege was already enabled and nothing changed.
                return new PrivilegeScope(token, before, before.PrivilegeCount != 0);
            }
            catch
            {
                _ = CloseHandle(token);
                throw;
            }
        }

        public void Dispose()
        {
            if (token == 0)
            {
                return;
            }

            if (changed)
            {
                TokenPrivileges restore = previous;
                _ = AdjustTokenPrivileges(token, 0, ref restore, 0, 0, 0);
            }

            _ = CloseHandle(token);
        }
    }

    private static void EnableOwnershipPrivileges()
    {
        const uint TokenAdjustPrivileges = 0x20;
        const uint TokenQuery = 0x8;
        const uint PrivilegeEnabled = 0x2;
        if (OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out nint token) == 0)
        {
            return;
        }

        try
        {
            foreach (string name in new[] { "SeTakeOwnershipPrivilege", "SeRestorePrivilege" })
            {
                if (LookupPrivilegeValue(null, name, out long luid) == 0)
                {
                    continue;
                }

                TokenPrivileges privileges = new()
                {
                    PrivilegeCount = 1,
                    LuidLow = unchecked((uint)luid),
                    LuidHigh = (int)(luid >> 32),
                    Attributes = PrivilegeEnabled
                };
                _ = AdjustTokenPrivileges(token, 0, ref privileges, 0, 0, 0);
            }
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    [LibraryImport("ADVAPI32.dll", EntryPoint = "ChangeServiceConfigW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ChangeServiceConfigW(
        nint hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        nint lpBinaryPathName,
        nint lpLoadOrderGroup,
        nint lpdwTagId,
        nint lpDependencies,
        nint lpServiceStartName,
        nint lpPassword,
        nint lpDisplayName);

    private static void SetStartType(CloseServiceHandleSafeHandle service, SERVICE_START_TYPE startType)
    {
        bool added = false;
        try
        {
            service.DangerousAddRef(ref added);
            if (ChangeServiceConfigW(
                    service.DangerousGetHandle(),
                    ServiceNoChange,
                    (uint)startType,
                    ServiceNoChange,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            if (added)
            {
                service.DangerousRelease();
            }
        }
    }

    private static unsafe void StopAndWait(CloseServiceHandleSafeHandle service)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            SERVICE_STATUS_PROCESS process = ReadProcess(service);
            string state = StateName(process);
            if (state == "stopped")
            {
                EnsurePendingRestoreSettled(process.dwWin32ExitCode);
                return;
            }

            if (state == "stop pending")
            {
                Thread.Sleep(200);
                continue;
            }

            if (!PInvoke.ControlService(service, ServiceControlStop, out SERVICE_STATUS _))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is ErrorServiceNotActive or ErrorInvalidServiceControl or ErrorServiceCannotAcceptCtrl)
                {
                    Thread.Sleep(200);
                    continue;
                }

                throw new Win32Exception(error);
            }

            Thread.Sleep(200);
        }

        throw new NvApiException("Timed out waiting for the OpenThunderControl service to stop.");
    }

    private static string? TryReadStateName()
    {
        try
        {
            unsafe
            {
                using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
                using CloseServiceHandleSafeHandle service = Open(manager, ServiceQueryStatus, missingOk: true);
                if (service.IsInvalid)
                {
                    return MissingState;
                }

                return ReadState(service);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or NvApiException)
        {
            return null;
        }
    }

    private const string MissingState = "missing";

    private static unsafe string ReadState(CloseServiceHandleSafeHandle service)
    {
        return StateName(ReadProcess(service));
    }

    private static string StateName(SERVICE_STATUS_PROCESS process)
    {
        return process.dwCurrentState switch
        {
            SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED => "stopped",
            SERVICE_STATUS_CURRENT_STATE.SERVICE_START_PENDING => "start pending",
            SERVICE_STATUS_CURRENT_STATE.SERVICE_STOP_PENDING => "stop pending",
            SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING => "running",
            SERVICE_STATUS_CURRENT_STATE.SERVICE_CONTINUE_PENDING => "continue pending",
            SERVICE_STATUS_CURRENT_STATE.SERVICE_PAUSE_PENDING => "pause pending",
            SERVICE_STATUS_CURRENT_STATE.SERVICE_PAUSED => "paused",
            _ => process.dwCurrentState.ToString()
        };
    }

    private static unsafe SERVICE_STATUS_PROCESS ReadProcess(CloseServiceHandleSafeHandle service)
    {
        Span<byte> buffer = stackalloc byte[Marshal.SizeOf<SERVICE_STATUS_PROCESS>()];
        if (!PInvoke.QueryServiceStatusEx(service, SC_STATUS_TYPE.SC_STATUS_PROCESS_INFO, buffer, out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return MemoryMarshal.Read<SERVICE_STATUS_PROCESS>(buffer);
    }

    private static unsafe string? ReadBinaryPath(CloseServiceHandleSafeHandle service)
    {
        if (!PInvoke.QueryServiceConfig(service, null, 0, out uint needed) && needed == 0)
        {
            return null;
        }

        byte* buffer = stackalloc byte[(int)needed];
        if (!PInvoke.QueryServiceConfig(service, (QUERY_SERVICE_CONFIGW*)buffer, needed, out needed))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return ((QUERY_SERVICE_CONFIGW*)buffer)->lpBinaryPathName.ToString();
    }

    private static unsafe SERVICE_START_TYPE ReadStartType(CloseServiceHandleSafeHandle service)
    {
        if (!PInvoke.QueryServiceConfig(service, null, 0, out uint needed) && needed == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        byte* buffer = stackalloc byte[(int)needed];
        if (!PInvoke.QueryServiceConfig(service, (QUERY_SERVICE_CONFIGW*)buffer, needed, out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return ((QUERY_SERVICE_CONFIGW*)buffer)->dwStartType;
    }

    private static void RestoreStartType(CloseServiceHandleSafeHandle service, SERVICE_START_TYPE startType)
    {
        // A restart queued by an earlier failure still fires unless the service
        // stays disabled until that delay has passed.
        Thread.Sleep(TimeSpan.FromSeconds(RecoveryQuietSeconds));
        SetStartType(service, startType);
    }

    private static void WithServiceControl(Action action)
    {
        PrepareInstallDirectory();
        string lockPath = ServiceControlLock.PathFor(OtcPaths.InstallDirectory);
        if (File.Exists(lockPath))
        {
            RejectReparsePoint(lockPath, "The OpenThunderControl service-control lock is a link.");
            GrantAdministratorsAndSystem(lockPath, directory: false);
        }

        using FileStream control = ServiceControlLock.Acquire(
            lockPath,
            TimeSpan.FromSeconds(90),
            () =>
            {
                PrepareInstallDirectory();
                CreateSecureLockFile(lockPath);
            });
        try
        {
            action();
        }
        finally
        {
            control.Dispose();
            TryDeleteInstallDirectory();
        }
    }

    private static void PrepareInstallDirectory()
    {
        DirectoryInfo info = new(OtcPaths.InstallDirectory);
        if (!info.Exists)
        {
            info.Create(InstallDirectorySecurity());
            info.Refresh();
        }

        RejectReparsePoint(info.FullName, "The OpenThunderControl install directory is a link, so the service-control lock cannot be trusted.");
        EnableOwnershipPrivileges();
        info.SetAccessControl(InstallDirectorySecurity());
    }

    private static void CreateSecureLockFile(string path)
    {
        FileInfo info = new(path);
        if (info.Exists)
        {
            return;
        }

        try
        {
            using FileStream created = info.Create(
                FileMode.CreateNew,
                FileSystemRights.FullControl,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None,
                AdminFileSecurity());
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another elevated command created the lock file first.
        }
    }

    private static void RejectReparsePoint(string path, string message)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new NvApiException(message);
        }
    }

    private static DirectorySecurity InstallDirectorySecurity()
    {
        DirectorySecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        AddFullControl(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static FileSecurity AdminFileSecurity()
    {
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        AddFullControl(security, InheritanceFlags.None);
        return security;
    }

    private static void AddFullControl(FileSystemSecurity security, InheritanceFlags inherit)
    {
        foreach (WellKnownSidType principal in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(principal, null),
                FileSystemRights.FullControl,
                inherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
    }

    internal static void CaptureMarkerlessExitObligation()
    {
        if (TryReadServiceWin32ExitCode() == 1)
        {
            FanRestorePending.RetainUnverifiedIfMarkerless();
        }
    }

    private static uint? TryReadServiceWin32ExitCode()
    {
        try
        {
            using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
            using CloseServiceHandleSafeHandle service = Open(manager, ServiceQueryStatus, missingOk: true);
            if (service.IsInvalid)
            {
                return null;
            }

            return ReadProcess(service).dwWin32ExitCode;
        }
        catch (Exception ex) when (ex is Win32Exception or NvApiException)
        {
            return null;
        }
    }

    private static void EnsurePendingRestoreSettled(uint win32ExitCode)
    {
        MarkerRead marker = FanRestorePending.Read();
        MarkerStatus retained = FanRestorePending.ReadUnverified();
        if (retained == MarkerStatus.Unknown && marker.Status != MarkerStatus.Present)
        {
            throw new NvApiException(
                "Fan restoration could not be verified because the unverified-restore record could not be read.");
        }

        RestoreSettlement settlement = FanRestorePending.Classify(
            win32ExitCode,
            marker.Status,
            FanRestorePending.ReadSettled(),
            unverifiedRetained: retained == MarkerStatus.Present);
        switch (settlement)
        {
            case RestoreSettlement.Clear:
            case RestoreSettlement.Settled:
                FanRestorePending.RetireStaleUnverifiedOnCleanStop(win32ExitCode);
                return;
            case RestoreSettlement.UnreadablePending:
                throw new NvApiException(
                    "Fan restoration could not be verified because the pending marker could not be read.");
            case RestoreSettlement.UnreadableSettled:
                throw new NvApiException(
                    "Fan restoration could not be verified because the confirmation record could not be read.");
            case RestoreSettlement.Unverified:
                throw new NvApiException(UnconfirmedAutomaticControl);
            case RestoreSettlement.VerifyPending:
                if (!FanRestorePending.NamesEveryGpu(marker.Targets))
                {
                    throw new NvApiException(
                        "The restore marker does not name every captured GPU, so a missing card cannot be confirmed.");
                }

                if (!AutomaticControlIsConfirmed(marker.Targets))
                {
                    throw new NvApiException(UnconfirmedAutomaticControl);
                }

                FanRestorePending.Settle();
                return;
            default:
                throw new InvalidOperationException($"Unexpected restore settlement '{settlement}'.");
        }
    }

    internal static bool TryClearConfirmedMarker()
    {
        MarkerRead marker = FanRestorePending.Read();
        if (marker.Status == MarkerStatus.Unknown)
        {
            return false;
        }

        if (marker.Status != MarkerStatus.Present)
        {
            return true;
        }

        if (!AutomaticControlIsConfirmed(marker.Targets))
        {
            return false;
        }

        FanRestorePending.Clear();
        return true;
    }

    private static bool AutomaticControlIsConfirmed(IReadOnlyList<PendingTarget> targets)
    {
        if (!FanRestorePending.NamesEveryGpu(targets))
        {
            return false;
        }

        try
        {
            using FanWriterLock? gate = FanWriterLock.TryAcquire(TimeSpan.Zero);
            if (gate is null)
            {
                return false;
            }

            using NvFanController controller = new();
            return FanRestorePending.AllCapturedFansAreAutomatic(targets, controller.ReadConfirmationInventory(targets));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static unsafe CloseServiceHandleSafeHandle Open(CloseServiceHandleSafeHandle manager, uint access, bool missingOk)
    {
        CloseServiceHandleSafeHandle service = PInvoke.OpenService(manager, ServiceName, access);
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (missingOk && error == ErrorServiceDoesNotExist)
            {
                return service;
            }

            if (error == ErrorServiceDoesNotExist)
            {
                throw new NvApiException($"Service '{ServiceName}' is not installed.");
            }

            throw new Win32Exception(error);
        }

        return service;
    }

    private static string InstallBinary()
    {
        string? source = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new NvApiException("The current process path is not available, so the service binary cannot be installed.");
        }

        RejectFrameworkDependent(source);
        Directory.CreateDirectory(OtcPaths.InstallDirectory);
        string dest = OtcPaths.InstalledExecutable;
        if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(source, dest, overwrite: true);
        }

        return dest;
    }

    private static void RejectFrameworkDependent(string source)
    {
        string file = Path.GetFileName(source);
        if (file.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || file.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new NvApiException(
                "otc service install must be run from the published NativeAOT otc.exe, not the dotnet host.");
        }

        string? directory = Path.GetDirectoryName(source);
        string stem = Path.GetFileNameWithoutExtension(source);
        if (directory is not null
            && (File.Exists(Path.Combine(directory, stem + ".dll"))
                || File.Exists(Path.Combine(directory, stem + ".deps.json"))))
        {
            throw new NvApiException(
                "otc service install requires the NativeAOT otc.exe. Framework-dependent builds are not installed because the service image is only the executable.");
        }
    }

    private static bool SavedConfigAllowsThunderMaster()
    {
        if (!File.Exists(OtcPaths.ConfigPath))
        {
            return false;
        }

        return ServiceConfig.Load(OtcPaths.ConfigPath, () => RequireTrustedConfig()).AllowThunderMaster;
    }

    private static bool InstallAllowsThunderMaster(string? seedConfigPath, bool resetConfig, bool allowThunderMaster)
    {
        if (allowThunderMaster)
        {
            return true;
        }

        if (File.Exists(OtcPaths.ConfigPath) && !resetConfig)
        {
            return ServiceConfig.Load(OtcPaths.ConfigPath).AllowThunderMaster;
        }

        if (!string.IsNullOrWhiteSpace(seedConfigPath))
        {
            return ServiceConfig.Load(seedConfigPath).AllowThunderMaster;
        }

        return false;
    }

    private static string SeedConfig(string? seedConfigPath, bool resetConfig)
    {
        Directory.CreateDirectory(OtcPaths.DataDirectory);
        GrantAdministratorsAndSystem(OtcPaths.DataDirectory, directory: true);
        if (File.Exists(OtcPaths.ConfigPath))
        {
            GrantAdministratorsAndSystem(OtcPaths.ConfigPath, directory: false);
        }

        if (!File.Exists(OtcPaths.ConfigPath) || resetConfig)
        {
            ServiceConfig loaded;
            if (!string.IsNullOrWhiteSpace(seedConfigPath))
            {
                if (!File.Exists(seedConfigPath))
                {
                    throw new FileNotFoundException($"Service config '{seedConfigPath}' was not found.", seedConfigPath);
                }

                loaded = ServiceConfig.Load(seedConfigPath);
            }
            else
            {
                loaded = ServiceConfig.Default();
            }

            // --allow-thundermaster is a one-shot start argument. It is not copied into the
            // saved config, including a fresh file written by --no-start.
            ServiceConfig.Save(OtcPaths.ConfigPath, loaded);
        }

        if (File.Exists(OtcPaths.ConfigPath))
        {
            GrantAdministratorsAndSystem(OtcPaths.ConfigPath, directory: false);
        }

        return OtcPaths.ConfigPath;
    }

    internal static void RequireTrustedConfig(string? configPath = null)
    {
        string path = string.IsNullOrWhiteSpace(configPath) ? OtcPaths.ConfigPath : configPath;
        string? directory = Path.GetDirectoryName(path);
        if ((File.Exists(path) && AllowsUntrustedWrite(path, directory: false))
            || (!string.IsNullOrEmpty(directory)
                && Directory.Exists(directory)
                && AllowsUntrustedWrite(directory, directory: true)))
        {
            throw new NvApiException(
                "The OpenThunderControl config is not limited to SYSTEM and Administrators. The service will not apply it.");
        }
    }

    private static bool ExistingConfigIsUntrusted()
    {
        return File.Exists(OtcPaths.ConfigPath)
            && (AllowsUntrustedWrite(OtcPaths.ConfigPath, directory: false)
                || AllowsUntrustedWrite(OtcPaths.DataDirectory, directory: true));
    }

    private static bool AllowsUntrustedWrite(string path, bool directory)
    {
        FileSystemSecurity security = directory
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        if (HasUntrustedOwner(security))
        {
            return true;
        }

        const FileSystemRights dangerous = FileSystemRights.Write
            | FileSystemRights.Delete
            | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership
            | FileSystemRights.DeleteSubdirectoriesAndFiles;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & dangerous) == 0)
            {
                continue;
            }

            if (rule.IdentityReference is not SecurityIdentifier sid || !IsServicePrincipal(sid))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUntrustedOwner(FileSystemSecurity security)
    {
        IdentityReference? owner;
        try
        {
            owner = security.GetOwner(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            return true;
        }

        return owner is not SecurityIdentifier sid || !IsServicePrincipal(sid);
    }

    private static bool IsServicePrincipal(SecurityIdentifier sid)
    {
        return sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
    }

    private static void GrantAdministratorsAndSystem(string path, bool directory)
    {
        EnableOwnershipPrivileges();
        InheritanceFlags inherit = directory
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;
        FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        AddFullControl(security, inherit);

        if (directory)
        {
            new DirectoryInfo(path).SetAccessControl((DirectorySecurity)security);
        }
        else
        {
            new FileInfo(path).SetAccessControl((FileSecurity)security);
        }
    }

    private static void RemoveInstalledBinary()
    {
        string dest = OtcPaths.InstalledExecutable;
        if (!File.Exists(dest))
        {
            TryDeleteInstallDirectory();
            return;
        }

        string? self = Environment.ProcessPath;
        bool runningFromInstall = self is not null
            && string.Equals(Path.GetFullPath(self), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase);
        if (!runningFromInstall)
        {
            DeleteInstalledExecutable(dest);
            TryDeleteInstallDirectory();
            return;
        }

        string retired = Path.Combine(
            OtcPaths.InstallDirectory,
            $"otc.exe.removing-{Environment.ProcessId}");
        File.Move(dest, retired, overwrite: true);
        ProcessStartInfo cleanup = new()
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        string lockPath = ServiceControlLock.PathFor(OtcPaths.InstallDirectory);
        cleanup.Arguments =
            $"/d /s /c \"ping -n 3 127.0.0.1 >nul & del /f /q \"{retired}\" & del /f /q \"{lockPath}\" & rmdir \"{OtcPaths.InstallDirectory}\"\"";
        _ = Process.Start(cleanup);
    }

    private static void DeleteInstalledExecutable(string dest)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(dest);
                return;
            }
            catch (Exception ex) when (attempt < 25 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void TryDeleteInstallDirectory()
    {
        if (Directory.Exists(OtcPaths.InstallDirectory) && Directory.GetFileSystemEntries(OtcPaths.InstallDirectory).Length == 0)
        {
            Directory.Delete(OtcPaths.InstallDirectory);
        }
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The OpenThunderControl Windows service requires Windows.");
        }
    }

    private static void RequireElevated()
    {
        RequireWindows();
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new NvApiException("This service command must be run from an elevated process.");
        }
    }

    private static unsafe void EnsureNotInstalled()
    {
        using CloseServiceHandleSafeHandle manager = OpenManager(ScManagerConnect);
        using CloseServiceHandleSafeHandle service = Open(manager, ServiceQueryStatus, missingOk: true);
        if (!service.IsInvalid)
        {
            throw new NvApiException($"Service '{ServiceName}' is already installed. Uninstall it before installing again.");
        }
    }

    private static unsafe void TryDelete(CloseServiceHandleSafeHandle service)
    {
        if (!service.IsInvalid)
        {
            _ = PInvoke.DeleteService(service);
        }
    }
}

[SupportedOSPlatform("windows5.1.2600")]
public static class WindowsServiceHost
{
    private const uint ServiceWin32OwnProcess = 0x10;
    private const uint ServiceAcceptStop = 0x1;
    private const uint ServiceAcceptShutdown = 0x4;
    private const uint ServiceControlStop = 0x1;
    private const uint ServiceControlShutdown = 0x5;
    private const uint ServiceControlInterrogate = 0x4;
    private const uint StartPending = 0x2;
    private const uint Running = 0x4;
    private const uint StopPending = 0x3;
    private const uint Stopped = 0x1;

    private static readonly object StatusLock = new();
    private static string? s_configPath;
    private static bool s_allowThunderMaster;
    private static CancellationTokenSource? s_cancel;
    private static SERVICE_STATUS_HANDLE s_statusHandle;
    private static uint s_state = Stopped;
    private static uint s_checkpoint;

    public static void Run(string? configPath, bool allowThunderMaster = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("otc service run requires Windows and must be started by the Service Control Manager.");
        }

        s_configPath = string.IsNullOrWhiteSpace(configPath) ? OtcPaths.ConfigPath : configPath;
        s_allowThunderMaster = allowThunderMaster;
        unsafe
        {
            fixed (char* name = WindowsServiceManager.ServiceName)
            {
                SERVICE_TABLE_ENTRYW* table = stackalloc SERVICE_TABLE_ENTRYW[2];
                table[0] = new SERVICE_TABLE_ENTRYW
                {
                    lpServiceName = new PWSTR(name),
                    lpServiceProc = &ServiceMain
                };
                if (!PInvoke.StartServiceCtrlDispatcher(new ReadOnlySpan<SERVICE_TABLE_ENTRYW>(table, 2)))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void ServiceMain(uint argc, PWSTR* argv)
    {
        bool allowFromStart = s_allowThunderMaster || AllowsThunderMasterArgument(argc, argv);
        s_statusHandle = PInvoke.RegisterServiceCtrlHandlerEx(WindowsServiceManager.ServiceName, &HandlerEx, null);
        if (s_statusHandle == default)
        {
            return;
        }

        // The previous Win32 exit code is still the stopped service's code until the first status update.
        try
        {
            WindowsServiceManager.CaptureMarkerlessExitObligation();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            WindowsServiceManager.RestoreHeldFailureRecovery();
        }
        catch (Exception ex) when (ex is Win32Exception or NvApiException or IOException or UnauthorizedAccessException or FormatException)
        {
            LogServiceFailure(ex);
        }

        SetState(StartPending, 0, 3000);
        s_cancel = new CancellationTokenSource();
        uint exitCode = 0;
        bool markerConfirmed = true;
        bool admissionRefused = false;
        Thread worker = new(() =>
        {
            try
            {
                string configPath = s_configPath ?? OtcPaths.ConfigPath;
                WindowsServiceManager.RequireTrustedConfig(configPath);
                ServiceConfig config = ServiceConfig.Load(
                    configPath,
                    () => WindowsServiceManager.RequireTrustedConfig(configPath));
                RollingFileLogger logger = new(OtcPaths.LogPath);
                bool allowThunderMaster = allowFromStart || config.AllowThunderMaster;
                ThunderMasterDetector.EnsureNotRunning(allowThunderMaster, forService: true);
                bool sessionOpened = false;
                FanControlRunner runner = new(
                    () => new NvFanController(),
                    message => LogBestEffort(logger, message),
                    onSessionStarted: session =>
                    {
                        sessionOpened = true;
                        FanRestorePending.MarkCaptured(session.CapturedGpus, config.CoolerId);
                    },
                    beforeSession: () => ThunderMasterDetector.EnsureNotRunning(allowThunderMaster, forService: true));
                bool settled = false;
                while (!s_cancel.IsCancellationRequested)
                {
                    using FanWriterLock? gate = FanWriterLock.TryAcquire(TimeSpan.FromSeconds(1));
                    if (gate is null)
                    {
                        LogBestEffort(logger, FanWriterLock.BusyMessage);
                        continue;
                    }

                    try
                    {
                        try
                        {
                            // ThunderMaster can start while this worker waits for the fan-writer lock.
                            ThunderMasterDetector.EnsureNotRunning(allowThunderMaster, forService: true);
                            runner.Run(config, s_cancel.Token, restoreAutomatic: true);
                        }
                        catch (FanRestoreException)
                        {
                            throw;
                        }

                        if (sessionOpened)
                        {
                            markerConfirmed = ClearConfirmedMarker(logger);
                            settled = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (sessionOpened)
                        {
                            markerConfirmed = ClearConfirmedMarker(logger);
                            settled = true;
                        }
                    }

                    break;
                }

                if (!settled)
                {
                    markerConfirmed = ConfirmSessionlessStop(logger);
                }
            }
            catch (OperationCanceledException)
            {
                markerConfirmed = ConfirmSessionlessStop(new RollingFileLogger(OtcPaths.LogPath));
            }
            catch (FanRestoreException ex)
            {
                exitCode = 1;
                LogServiceFailure(ex);
            }
            catch (Exception ex) when (ThunderMasterDetector.IsAdmissionRefusal(ex))
            {
                exitCode = 2;
                admissionRefused = true;
                LogServiceFailure(ex);
            }
            catch (Exception ex)
            {
                exitCode = 2;
                LogServiceFailure(ex);
            }
        })
        {
            IsBackground = true,
            Name = "OpenThunderControl"
        };
        worker.Start();
        SetState(Running, ServiceAcceptStop | ServiceAcceptShutdown, 0);
        worker.Join();
        s_cancel.Dispose();
        s_cancel = null;
        uint reported = FanRestorePending.StopExitCode(exitCode, markerConfirmed);
        try
        {
            FanRestorePending.NoteReportedStop(reported);
            reported = FanRestorePending.PublishedStopCode(reported, FanRestorePending.ReadUnverified());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        string? heldRecovery = null;
        if (admissionRefused)
        {
            // The nonzero code stays, so a later stop still sees the restore obligation.
            // The saved actions are written back by a separate process after this stop is published.
            try
            {
                heldRecovery = WindowsServiceManager.TryHoldFailureRecovery();
            }
            catch (Exception ex) when (ex is Win32Exception or NvApiException or IOException or UnauthorizedAccessException)
            {
                LogServiceFailure(ex);
            }
        }

        if (heldRecovery is not null)
        {
            try
            {
                WindowsServiceManager.StartRecoveryRelease(heldRecovery);
            }
            catch (Exception ex)
            {
                LogServiceFailure(ex);
            }
        }

        SetState(Stopped, 0, 0, reported);
    }

    private static unsafe bool AllowsThunderMasterArgument(uint argc, PWSTR* argv)
    {
        if (argv is null)
        {
            return false;
        }

        for (uint i = 0; i < argc; i++)
        {
            string? argument = argv[i].ToString();
            if (string.Equals(argument, ThunderMasterDetector.AllowOption, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint HandlerEx(uint control, uint eventType, void* eventData, void* context)
    {
        _ = eventType;
        _ = eventData;
        _ = context;
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                SetState(StopPending, 0, 15000);
                s_cancel?.Cancel();
                return 0;
            case ServiceControlInterrogate:
                lock (StatusLock)
                {
                    uint accepted = s_state == Running ? ServiceAcceptStop | ServiceAcceptShutdown : 0;
                    PublishStatus(s_state, accepted, s_checkpoint, 0);
                }

                return 0;
            default:
                return 0;
        }
    }

    private static unsafe void SetState(uint state, uint accepted, uint waitHint, uint exitCode = 0)
    {
        lock (StatusLock)
        {
            s_state = state;
            s_checkpoint = state is StartPending or StopPending ? s_checkpoint + 1 : 0;
            PublishStatus(s_state, accepted, s_checkpoint, waitHint, exitCode);
        }
    }

    private static bool ConfirmSessionlessStop(RollingFileLogger logger)
    {
        MarkerStatus pendingBefore = FanRestorePending.Read().Status;
        MarkerStatus unverified = FanRestorePending.ReadUnverified();
        bool cleared = ClearConfirmedMarker(logger);
        return FanRestorePending.SessionlessStopConfirmsRestore(pendingBefore, unverified, cleared);
    }

    private static bool ClearConfirmedMarker(RollingFileLogger logger)
    {
        try
        {
            return WindowsServiceManager.TryClearConfirmedMarker();
        }
        catch (Exception ex)
        {
            LogBestEffort(logger, $"The fan restore marker could not be removed ({ex.Message}).");
            return true;
        }
    }

    private static void LogServiceFailure(Exception ex)
    {
        try
        {
            LogBestEffort(new RollingFileLogger(OtcPaths.LogPath), ex.Message);
        }
        catch (Exception)
        {
            // The SCM stop status is the remaining signal.
        }
    }

    private static void LogBestEffort(RollingFileLogger logger, string message)
    {
        try
        {
            logger.Write(message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static unsafe void PublishStatus(uint state, uint accepted, uint checkpoint, uint waitHint, uint exitCode = 0)
    {
        SERVICE_STATUS status = new()
        {
            dwServiceType = ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = (SERVICE_STATUS_CURRENT_STATE)state,
            dwControlsAccepted = accepted,
            dwWin32ExitCode = exitCode,
            dwCheckPoint = checkpoint,
            dwWaitHint = waitHint
        };
        _ = PInvoke.SetServiceStatus(s_statusHandle, &status);
    }
}
