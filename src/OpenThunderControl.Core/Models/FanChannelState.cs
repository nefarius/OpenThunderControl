namespace OpenThunderControl.Models;

public sealed record FanChannelState
{
    public required uint CoolerId { get; init; }

    public FanControlMode Mode { get; init; }

    public uint Rpm { get; init; }

    public uint DutyPercent { get; init; }

    public uint TargetPercent { get; init; }

    public uint MinPercent { get; init; }

    public uint MaxPercent { get; init; }

    public uint? MaximumRpm { get; init; }

    public bool? FanStopEnabled { get; init; }
}
