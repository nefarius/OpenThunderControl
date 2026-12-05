using OpenThunderControl.Models;

namespace OpenThunderControl;

internal static class ConsoleRenderer
{
    public static void WriteStatus(StatusReport report, TextWriter writer, bool useColor)
    {
        foreach (GpuSummary gpu in report.Gpus)
        {
            string temp = gpu.TemperatureC is int c ? $"{c} C" : "n/a";
            Write(writer, useColor, ConsoleColor.Cyan, $"GPU {gpu.Index}  {gpu.Name}");
            writer.WriteLine($"  PCI {gpu.Pci.VendorDevice}  temp {temp}");
            if (gpu.Fans.Count == 0)
            {
                writer.WriteLine("  (no client fan coolers)");
                continue;
            }

            writer.WriteLine("  Fan  Mode    Duty  RPM   Target  Range    FanStop   MaxRPM");
            foreach (FanChannelState fan in gpu.Fans)
            {
                string fanStop = fan.FanStopEnabled is bool enabled ? (enabled ? "on" : "off") : "n/a";
                string maxRpm = fan.MaximumRpm is uint rpm ? rpm.ToString() : "n/a";
                writer.WriteLine(
                    $"  {fan.CoolerId,-4} {fan.Mode,-7} {fan.DutyPercent,3}%  {fan.Rpm,4}  {fan.TargetPercent,3}%    {fan.MinPercent,3}-{fan.MaxPercent,-3}  {fanStop,-8} {maxRpm}");
            }
        }
    }

    public static void WriteJson(StatusReport report, TextWriter writer)
    {
        writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, OtcJsonContext.Default.StatusReport));
    }

    public static void WriteServiceStatus(ServiceStatusReport report, TextWriter writer, bool json)
    {
        if (json)
        {
            writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, OtcJsonContext.Default.ServiceStatusReport));
            return;
        }

        writer.WriteLine($"State: {report.State}");
        writer.WriteLine($"Binary: {report.BinaryPath ?? "n/a"}");
        writer.WriteLine($"Config: {report.ConfigPath}");
        writer.WriteLine($"Log: {report.LogPath}");
    }

    private static void Write(TextWriter writer, bool useColor, ConsoleColor color, string text)
    {
        if (useColor && !Console.IsOutputRedirected)
        {
            ConsoleColor previous = Console.ForegroundColor;
            Console.ForegroundColor = color;
            writer.WriteLine(text);
            Console.ForegroundColor = previous;
            return;
        }

        writer.WriteLine(text);
    }
}
