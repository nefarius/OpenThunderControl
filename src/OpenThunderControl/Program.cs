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
                return Hold(
                    controller,
                    parsed,
                    session => controller.SetDuty(percent, parsed.GpuIndex, parsed.CoolerId, parsed.Force, session));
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
        IReadOnlyList<int> gpuIndexes = controller.GetGpuIndexes(options.GpuIndex);
        int intervalMs = Math.Max(500, (options.IntervalSeconds ?? 2) * 1000);
        object fanGate = new();
        using FanControlSession session = controller.BeginSession(options.GpuIndex, options.CoolerId);
        using ManualResetEventSlim done = new(false);
        ConsoleRestoreHook.Register(() =>
        {
            RestoreResult result;
            lock (fanGate)
            {
                result = session.Restore();
            }

            WriteRestoreOutcome(result);
            Console.Error.Flush();
            done.Set();
        });

        int[] previous = Enumerable.Repeat(-1, gpuIndexes.Count).ToArray();
        Console.Error.WriteLine("Curve/floor active. Ctrl+C restores the previous fan policy.");
        int restoreExit = ExitOk;
        try
        {
            while (!done.Wait(0))
            {
                lock (fanGate)
                {
                    if (session.IsRestored)
                    {
                        break;
                    }

                    for (int i = 0; i < gpuIndexes.Count; i++)
                    {
                        int gpuIndex = gpuIndexes[i];
                        int? temp = controller.ReadTemperatureC(gpuIndex);
                        if (temp is null)
                        {
                            throw new NvApiException(
                                $"GPU {gpuIndex} temperature is not available; cannot run a temperature curve.");
                        }

                        previous[i] = controller.ApplyCurveDuty(
                            config,
                            temp.Value,
                            previous[i],
                            gpuIndex,
                            options.CoolerId,
                            session);
                        Console.Error.WriteLine(
                            gpuIndexes.Count == 1
                                ? $"{DateTime.Now:HH:mm:ss}  {temp} C -> {previous[i]}%"
                                : $"{DateTime.Now:HH:mm:ss}  GPU {gpuIndex}  {temp} C -> {previous[i]}%");
                    }
                }

                if (done.Wait(intervalMs))
                {
                    break;
                }
            }
        }
        finally
        {
            restoreExit = CompleteRestore(session, fanGate);
            ConsoleRestoreHook.Unregister();
        }

        return restoreExit;
    }

    private static int Hold(NvFanController controller, CliOptions options, Func<FanControlSession, StatusReport> apply)
    {
        object fanGate = new();
        using FanControlSession session = controller.BeginSession(options.GpuIndex, options.CoolerId);
        using ManualResetEventSlim done = new(false);
        ConsoleRestoreHook.Register(() =>
        {
            RestoreResult result;
            lock (fanGate)
            {
                result = session.Restore();
            }

            WriteRestoreOutcome(result);
            Console.Error.Flush();
            done.Set();
        });

        int restoreExit = ExitOk;
        NvApiException? applyError = null;
        try
        {
            bool wrote;
            StatusReport? report = null;
            lock (fanGate)
            {
                if (session.IsRestored)
                {
                    wrote = false;
                }
                else
                {
                    report = apply(session);
                    wrote = true;
                }
            }

            if (wrote && report is not null)
            {
                if (options.Json)
                {
                    ConsoleRenderer.WriteStatus(report, Console.Error, useColor: false);
                }
                else
                {
                    WriteReport(report, options);
                }
            }
            else
            {
                Console.Error.WriteLine("Fan restore already ran; skipped the requested duty write.");
            }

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
        }
        catch (NvApiException ex)
        {
            applyError = ex;
        }
        finally
        {
            bool hadWrites = session.HasChanges;
            restoreExit = CompleteRestore(session, fanGate);
            if (applyError is not null && hadWrites && session.LastRestore.PreviousPolicy)
            {
                Console.Error.WriteLine("Restored previous fan policy after the duty write failed.");
            }

            ConsoleRestoreHook.Unregister();
        }

        if (applyError is not null)
        {
            Console.Error.WriteLine(applyError.Message);
            WriteReport(controller.Status(options.GpuIndex), options);
            return ExitRuntime;
        }

        WriteReport(controller.Status(options.GpuIndex), options);
        return restoreExit;
    }

    private static int CompleteRestore(FanControlSession session, object fanGate)
    {
        RestoreResult result;
        bool alreadyRestored;
        lock (fanGate)
        {
            alreadyRestored = session.IsRestored;
            result = session.Restore();
        }

        if (!alreadyRestored)
        {
            WriteRestoreOutcome(result);
        }

        return result.Failed ? ExitRuntime : ExitOk;
    }

    private static void WriteRestoreOutcome(RestoreResult result)
    {
        if (result.Failed)
        {
            Console.Error.WriteLine(
                result.Error is string error ? $"Fan restore failed: {error}" : "Fan restore failed.");
            return;
        }

        if (result.AutoFallback)
        {
            Console.Error.WriteLine("Previous fan policy restore failed; fell back to automatic control.");
            return;
        }

        if (result.PreviousPolicy)
        {
            Console.Error.WriteLine("Restored the previous fan policy.");
        }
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

            --hold / --duration best-effort restore the previous fan policy on timeout, Ctrl+C, or console close.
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
