namespace OpenThunderControl.Models;

public sealed record ServiceStatusReport
{
    public string State { get; init; } = "missing";

    public string? BinaryPath { get; init; }

    public string ConfigPath { get; init; } = "";

    public string LogPath { get; init; } = "";
}
