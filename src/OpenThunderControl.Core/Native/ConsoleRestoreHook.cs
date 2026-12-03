using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Windows.Win32;
using Windows.Win32.Foundation;

namespace OpenThunderControl.Native;

public static class ConsoleRestoreHook
{
    private static Action? s_restore;
    private static bool s_windowsRegistered;

    public static void Register(Action restore)
    {
        ArgumentNullException.ThrowIfNull(restore);
        s_restore = restore;
        Console.CancelKeyPress += OnCancel;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600))
        {
            RegisterWindows();
        }
    }

    public static void Unregister()
    {
        Console.CancelKeyPress -= OnCancel;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        if (OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600))
        {
            UnregisterWindows();
        }

        s_restore = null;
    }

    private static void OnCancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        InvokeRestore();
    }

    private static void OnProcessExit(object? sender, EventArgs e)
    {
        InvokeRestore();
    }

    private static void InvokeRestore()
    {
        Action? restore = Interlocked.Exchange(ref s_restore, null);
        restore?.Invoke();
    }

    [SupportedOSPlatform("windows5.1.2600")]
    private static unsafe void RegisterWindows()
    {
        if (s_windowsRegistered)
        {
            return;
        }

        if (!PInvoke.SetConsoleCtrlHandler(&WindowsHandler, true))
        {
            throw new InvalidOperationException("SetConsoleCtrlHandler failed.");
        }

        s_windowsRegistered = true;
    }

    [SupportedOSPlatform("windows5.1.2600")]
    private static unsafe void UnregisterWindows()
    {
        if (!s_windowsRegistered)
        {
            return;
        }

        _ = PInvoke.SetConsoleCtrlHandler(&WindowsHandler, false);
        s_windowsRegistered = false;
    }

    [SupportedOSPlatform("windows5.1.2600")]
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static BOOL WindowsHandler(uint ctrlType)
    {
        InvokeRestore();
        return true;
    }
}
