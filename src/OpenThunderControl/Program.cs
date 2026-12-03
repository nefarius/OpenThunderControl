using System.Globalization;
using System.Text.Json;

using OpenThunderControl.Models;
using OpenThunderControl.Native;
using OpenThunderControl.Services;

namespace OpenThunderControl;

internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitRuntime = 1;
    private const int ExitUsage = 64;

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return ExitOk;
        }

        string cmd = args[0].ToLowerInvariant();
        if (cmd is "-v" or "--version" or "version")
        {
            Console.WriteLine("otc 0.1.0");
            return ExitOk;
        }

        try
        {
            return cmd switch
            {
                "status" => RunHardware(args[1..], (controller, options) =>
                {
                    WriteReport(controller.Status(options.GpuIndex), options);
                    return ExitOk;
                }),
                "set" => RunSet(args[1..]),
                "auto" => RunHardware(args[1..], (controller, options) =>
                {
                    WriteReport(controller.SetAuto(options.GpuIndex, options.CoolerId), options);
                    return ExitOk;
                }),
                "fan-stop" => RunFanStop(args[1..]),
                "floor" => RunFloor(args[1..]),
                "curve" => RunCurve(args[1..]),
                _ => Unknown(args[0])
            };
        }
        catch (Exception ex) when (ex is NvApiException or PlatformNotSupportedException or ArgumentException or JsonException or FileNotFoundException)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitRuntime;
        }
    }

    private static int RunSet(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            Console.Error.WriteLine("Usage: otc set <percent> [--gpu n] [--fan id|all] [--hold] [--duration sec] [--force] [--json]");
            return ExitUsage;
        }

        if (!uint.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint percent) || percent > 100)
        {
            Console.Error.WriteLine("Duty percent must be an integer 0..100.");
            return ExitUsage;
        }

        CliOptions options = ParseOptions(args[1..], allowHold: true);
        if (options.HelpRequested)
        {
            return ExitOk;
        }

        if (options.UsageError is string error)
        {
            Console.Error.WriteLine(error);
            return ExitUsage;
        }

        return RunHardware(options, (controller, parsed) =>
        {
            if (parsed.Hold || parsed.DurationSeconds is not null)
            {
                return Hold(controller, parsed, () => controller.SetDuty(percent, parsed.GpuIndex, parsed.CoolerId, parsed.Force));
            }

            WriteReport(controller.SetDuty(percent, parsed.GpuIndex, parsed.CoolerId, parsed.Force), parsed);
            return ExitOk;
        });
    }

    private static int RunFanStop(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: otc fan-stop <on|off> [--gpu n] [--fan id|all] [--json]");
            return ExitUsage;
        }

        bool? enabled = args[0].ToLowerInvariant() switch
        {
            "on" or "1" or "true" => true,
            "off" or "0" or "false" => false,
            _ => null
        };

        if (enabled is null)
        {
            Console.Error.WriteLine("Fan Stop value must be on or off.");
            return ExitUsage;
        }

        return RunHardware(args[1..], (controller, options) =>
        {
            WriteReport(controller.SetFanStop(enabled.Value, options.GpuIndex, options.CoolerId), options);
            return ExitOk;
        });
    }

    private static int RunFloor(string[] args)
    {
        CliOptions options = ParseOptions(args, allowHold: false, allowCurve: true);
        if (options.HelpRequested)
        {
            return ExitOk;
        }

        if (options.UsageError is string error)
        {
            Console.Error.WriteLine(error);
            return ExitUsage;
        }

        if (options.MinDuty is null)
        {
            Console.Error.WriteLine("otc floor requires --min <percent>.");
            return ExitUsage;
        }

        CurveConfig config = CurveConfig.Floor(
            options.MinDuty.Value,
            options.RampStartC ?? 60,
            options.RampEndC ?? 80,
            options.MaxDuty ?? 100,
            options.HysteresisC ?? 2);
        CurveEvaluator.Validate(config);
        return RunHardware(options, (controller, parsed) => RunLoop(controller, parsed, config));
    }

    private static int RunCurve(string[] args)
    {
        CliOptions options = ParseOptions(args, allowHold: false, allowCurve: true);
        if (options.HelpRequested)
        {
            return ExitOk;
        }

        if (options.UsageError is string error)
        {
            Console.Error.WriteLine(error);
            return ExitUsage;
        }

        if (string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            Console.Error.WriteLine("otc curve requires --config <path.json>.");
            return ExitUsage;
        }

        string json = File.ReadAllText(options.ConfigPath);
        CurveConfig config = JsonSerializer.Deserialize(json, OtcJsonContext.Default.CurveConfig)
            ?? throw new JsonException($"Failed to parse curve config '{options.ConfigPath}'.");
        CurveEvaluator.Validate(config);
        return RunHardware(options, (controller, parsed) => RunLoop(controller, parsed, config));
    }

    private static int RunLoop(NvFanController controller, CliOptions options, CurveConfig config)
    {
        int gpuIndex = options.GpuIndex ?? 0;
        int intervalMs = Math.Max(500, (options.IntervalSeconds ?? 2) * 1000);
        using FanControlSession session = controller.BeginSession(options.GpuIndex);
        using ManualResetEventSlim done = new(false);
        ConsoleRestoreHook.Register(() =>
        {
            session.Restore();
            done.Set();
        });

        int previous = -1;
        Console.Error.WriteLine("Curve/floor active. Ctrl+C restores automatic fan control.");
        try
        {
            while (!done.Wait(0))
            {
                int? temp = controller.ReadTemperatureC(gpuIndex);
                if (temp is null)
                {
                    throw new NvApiException("GPU temperature is not available; cannot run a temperature curve.");
                }

                previous = controller.ApplyCurveDuty(config, temp.Value, previous, options.GpuIndex, options.CoolerId);
                Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss}  {temp} C -> {previous}%");
                if (done.Wait(intervalMs))
                {
                    break;
                }
            }
        }
        finally
        {
            ConsoleRestoreHook.Unregister();
            session.Restore();
        }

        return ExitOk;
    }

    private static int Hold(NvFanController controller, CliOptions options, Func<StatusReport> apply)
    {
        using FanControlSession session = controller.BeginSession(options.GpuIndex);
        using ManualResetEventSlim done = new(false);
        ConsoleRestoreHook.Register(() =>
        {
            session.Restore();
            done.Set();
        });

        WriteReport(apply(), options);
        if (options.DurationSeconds is int seconds)
        {
            Console.Error.WriteLine($"Holding for {seconds}s. Ctrl+C restores the previous fan policy.");
            _ = done.Wait(TimeSpan.FromSeconds(seconds));
        }
        else
        {
            Console.Error.WriteLine("Holding until Ctrl+C. The previous fan policy is restored on exit.");
            done.Wait();
        }

        ConsoleRestoreHook.Unregister();
        session.Restore();
        WriteReport(controller.Status(options.GpuIndex), options);
        return ExitOk;
    }

    private static int RunHardware(string[] args, Func<NvFanController, CliOptions, int> action)
    {
        CliOptions options = ParseOptions(args);
        if (options.HelpRequested)
        {
            return ExitOk;
        }

        if (options.UsageError is string error)
        {
            Console.Error.WriteLine(error);
            return ExitUsage;
        }

        return RunHardware(options, action);
    }

    private static int RunHardware(CliOptions options, Func<NvFanController, CliOptions, int> action)
    {
        using NvFanController controller = new();
        return action(controller, options);
    }

    private static void WriteReport(StatusReport report, CliOptions options)
    {
        if (options.Json)
        {
            ConsoleRenderer.WriteJson(report, Console.Out);
            return;
        }

        ConsoleRenderer.WriteStatus(report, Console.Out, useColor: !options.NoColor && !Console.IsOutputRedirected);
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"Unknown command '{cmd}'.");
        PrintUsage();
        return ExitUsage;
    }

    private static CliOptions ParseOptions(string[] args, bool allowHold = false, bool allowCurve = false)
    {
        CliOptions options = new();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            bool haveNext = i + 1 < args.Length;
            switch (arg)
            {
                case "--gpu" when haveNext && int.TryParse(args[++i], out int gpu):
                    options.GpuIndex = gpu;
                    break;
                case "--fan" when haveNext:
                    string fan = args[++i];
                    if (!fan.Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!uint.TryParse(fan, out uint coolerId))
                        {
                            options.UsageError = "--fan must be a cooler id or 'all'.";
                            return options;
                        }

                        options.CoolerId = coolerId;
                    }

                    break;
                case "--json":
                    options.Json = true;
                    break;
                case "--no-color":
                    options.NoColor = true;
                    break;
                case "--force":
                    options.Force = true;
                    break;
                case "--hold" when allowHold:
                    options.Hold = true;
                    break;
                case "--duration" when allowHold && haveNext && int.TryParse(args[++i], out int seconds):
                    options.DurationSeconds = Math.Clamp(seconds, 1, 86400);
                    options.Hold = true;
                    break;
                case "--min" when allowCurve && haveNext && int.TryParse(args[++i], out int minDuty):
                    options.MinDuty = minDuty;
                    break;
                case "--max" when allowCurve && haveNext && int.TryParse(args[++i], out int maxDuty):
                    options.MaxDuty = maxDuty;
                    break;
                case "--ramp-start" when allowCurve && haveNext && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double rampStart):
                    options.RampStartC = rampStart;
                    break;
                case "--ramp-end" when allowCurve && haveNext && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double rampEnd):
                    options.RampEndC = rampEnd;
                    break;
                case "--hysteresis" when allowCurve && haveNext && double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double hysteresis):
                    options.HysteresisC = hysteresis;
                    break;
                case "--interval" when allowCurve && haveNext && int.TryParse(args[++i], out int interval):
                    options.IntervalSeconds = Math.Clamp(interval, 1, 60);
                    break;
                case "--config" when allowCurve && haveNext:
                    options.ConfigPath = args[++i];
                    break;
                case "-h" or "--help":
                    PrintUsage();
                    options.HelpRequested = true;
                    return options;
                default:
                    options.UsageError = $"Unrecognized argument '{arg}'.";
                    return options;
            }
        }

        return options;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            OpenThunderControl (otc) — NVIDIA Client Fan Coolers CLI

            Usage:
              otc status [--gpu n] [--json] [--no-color]
              otc set <percent> [--gpu n] [--fan id|all] [--hold] [--duration sec] [--force] [--json]
              otc auto [--gpu n] [--fan id|all] [--json]
              otc fan-stop <on|off> [--gpu n] [--fan id|all] [--json]
              otc floor --min <pct> [--ramp-start C] [--ramp-end C] [--max pct] [--hysteresis C] [--interval sec] [--gpu n] [--fan id|all]
              otc curve --config <path.json> [--interval sec] [--gpu n] [--fan id|all]

            --hold / --duration restore the previous fan policy on timeout, Ctrl+C, or console close.
            """);
    }

    private sealed class CliOptions
    {
        public int? GpuIndex { get; set; }

        public uint? CoolerId { get; set; }

        public bool Json { get; set; }

        public bool NoColor { get; set; }

        public bool Force { get; set; }

        public bool Hold { get; set; }

        public int? DurationSeconds { get; set; }

        public int? MinDuty { get; set; }

        public int? MaxDuty { get; set; }

        public double? RampStartC { get; set; }

        public double? RampEndC { get; set; }

        public double? HysteresisC { get; set; }

        public int? IntervalSeconds { get; set; }

        public string? ConfigPath { get; set; }

        public string? UsageError { get; set; }

        public bool HelpRequested { get; set; }
    }
}
