using System.Runtime.Versioning;

using OpenThunderControl.Models;
using OpenThunderControl.Native;
using OpenThunderControl.Services;

namespace OpenThunderControl;

internal static class CliService
{
    public static int Dispatch(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        ServiceFlags flags = Parse(args[1..]);
        if (flags.Help)
        {
            PrintUsage();
            return 0;
        }

        if (flags.Error is string error)
        {
            Console.Error.WriteLine(error);
            return 64;
        }

        if (flags.HoldId is not null && command != "release-recovery")
        {
            Console.Error.WriteLine("Unrecognized argument '--hold'.");
            return 64;
        }

        if (flags.AllowThunderMaster && command is "status" or "stop" or "uninstall")
        {
            Console.Error.WriteLine($"Unrecognized argument '{ThunderMasterDetector.AllowOption}'.");
            return 64;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600))
        {
            Console.Error.WriteLine("The OpenThunderControl Windows service requires Windows.");
            return 1;
        }

        return DispatchWindows(command, flags);
    }

    [SupportedOSPlatform("windows5.1.2600")]
    private static int DispatchWindows(string command, ServiceFlags flags)
    {
        return command switch
        {
            "install" => Invoke(() => WindowsServiceManager.Install(
                flags.ConfigPath,
                start: !flags.NoStart,
                resetConfig: flags.ResetConfig,
                allowThunderMaster: flags.AllowThunderMaster)),
            "uninstall" => Invoke(() => WindowsServiceManager.Uninstall(flags.Purge)),
            "start" => Invoke(() => WindowsServiceManager.Start(flags.AllowThunderMaster)),
            "stop" => Invoke(WindowsServiceManager.Stop),
            "status" => Status(flags.Json),
            "run" => RunService(flags.ConfigPath, flags.AllowThunderMaster),
            "release-recovery" => Invoke(() => WindowsServiceManager.ReleaseHeldFailureRecovery(flags.HoldId)),
            _ => Unknown(command)
        };
    }

    public static int RunForeground(string[] args)
    {
        ServiceFlags flags = Parse(args);
        if (flags.Help)
        {
            Console.WriteLine($"Usage: otc run [--config <path.json>] [{ThunderMasterDetector.AllowOption}]");
            return 0;
        }

        if (flags.Error is string error)
        {
            Console.Error.WriteLine(error);
            return 64;
        }

        if (flags.HoldId is not null)
        {
            Console.Error.WriteLine("Unrecognized argument '--hold'.");
            return 64;
        }

        if (flags.ConfigPath is not null && !File.Exists(flags.ConfigPath))
        {
            Console.Error.WriteLine($"Service config '{flags.ConfigPath}' was not found.");
            return 64;
        }

        ServiceConfig config = ServiceConfig.Load(flags.ConfigPath ?? OtcPaths.ConfigPath);
        bool allowThunderMaster = flags.AllowThunderMaster || config.AllowThunderMaster;
        return Program.WithFanWriter(allowThunderMaster, () => RunCurve(config, allowThunderMaster));
    }

    [SupportedOSPlatform("windows5.1.2600")]
    private static int Status(bool json)
    {
        ServiceStatusReport report = WindowsServiceManager.Status();
        ConsoleRenderer.WriteServiceStatus(report, Console.Out, json);
        return 0;
    }

    [SupportedOSPlatform("windows5.1.2600")]
    private static int RunService(string? configPath, bool allowThunderMaster)
    {
        if (configPath is not null && !File.Exists(configPath))
        {
            Console.Error.WriteLine($"Service config '{configPath}' was not found.");
            return 64;
        }

        WindowsServiceHost.Run(configPath, allowThunderMaster);
        return 0;
    }

    private static int RunCurve(ServiceConfig config, bool allowThunderMaster)
    {
        using CancellationTokenSource cancel = new();
        using ManualResetEventSlim restored = new(false);
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancel.Cancel();
        };
        ConsoleRestoreHook.Register(() =>
        {
            cancel.Cancel();
            restored.Wait();
        }, handleCancelKey: false);
        Console.Error.WriteLine("Fan curve active. Ctrl+C restores the previous fan policy.");
        try
        {
            FanControlRunner runner = new(
                () => new NvFanController(),
                Console.Error.WriteLine,
                beforeSession: () => ThunderMasterDetector.EnsureNotRunning(allowThunderMaster));
            runner.Run(config, cancel.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            restored.Set();
            ConsoleRestoreHook.Unregister();
        }
    }

    private static int Invoke(Action action)
    {
        action();
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown service command '{command}'.");
        PrintUsage();
        return 64;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            Usage:
              otc service install [--config <path.json>] [--no-start] [--reset-config] [--allow-thundermaster]
              otc service uninstall [--purge]
              otc service start [--allow-thundermaster]
              otc service stop
              otc service status [--json]
              otc service run [--config <path.json>] [--allow-thundermaster]
            """);
    }

    private static ServiceFlags Parse(string[] args)
    {
        ServiceFlags flags = new();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            bool haveNext = i + 1 < args.Length;
            switch (arg)
            {
                case "--config" when haveNext:
                    flags.ConfigPath = args[++i];
                    break;
                case "--no-start":
                    flags.NoStart = true;
                    break;
                case "--hold" when haveNext:
                    flags.HoldId = args[++i];
                    break;
                case "--reset-config":
                    flags.ResetConfig = true;
                    break;
                case "--purge":
                    flags.Purge = true;
                    break;
                case "--json":
                    flags.Json = true;
                    break;
                case ThunderMasterDetector.AllowOption:
                    flags.AllowThunderMaster = true;
                    break;
                case "-h" or "--help":
                    flags.Help = true;
                    return flags;
                default:
                    flags.Error = $"Unrecognized argument '{arg}'.";
                    return flags;
            }
        }

        return flags;
    }

    private sealed class ServiceFlags
    {
        public string? ConfigPath { get; set; }

        public string? HoldId { get; set; }

        public bool NoStart { get; set; }

        public bool ResetConfig { get; set; }

        public bool Purge { get; set; }

        public bool Json { get; set; }

        public bool AllowThunderMaster { get; set; }

        public bool Help { get; set; }

        public string? Error { get; set; }
    }
}
