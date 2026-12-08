using System.Text.Json;

using OpenThunderControl.Services;

namespace OpenThunderControl.Models;

public sealed record ServiceConfig
{
    public int? GpuIndex { get; init; }

    public uint? CoolerId { get; init; }

    public int IntervalSeconds { get; init; } = 2;

    public bool? FanStop { get; init; } = false;

    public int StartupRetrySeconds { get; init; } = 60;

    public bool AllowThunderMaster { get; init; }

    public CurveConfig Curve { get; init; } = CurveConfig.Floor(35, 45, 80, 100, 2, 83);

    public static ServiceConfig Default() => new();

    public static ServiceConfig Load(string path, Action? beforeRead = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            return Default();
        }

        beforeRead?.Invoke();
        string json = File.ReadAllText(path);
        ServiceConfig config = JsonSerializer.Deserialize(json, OtcJsonContext.Default.ServiceConfig)
            ?? throw new JsonException($"Failed to parse service config '{path}'.");
        Validate(config);
        return config;
    }

    public static void Save(string path, ServiceConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(config);
        Validate(config);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(config, OtcJsonContext.Default.ServiceConfig));
    }

    public static void Validate(ServiceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.IntervalSeconds is < 1 or > 60)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "IntervalSeconds must be 1..60.");
        }

        if (config.StartupRetrySeconds is < 0 or > 3600)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "StartupRetrySeconds must be 0..3600.");
        }

        CurveEvaluator.Validate(config.Curve);
    }
}
