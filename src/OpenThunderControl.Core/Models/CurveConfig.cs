namespace OpenThunderControl.Models;

public sealed record CurveConfig
{
    public int MinDuty { get; init; } = 30;

    public int MaxDuty { get; init; } = 100;

    public double RampStartC { get; init; } = 60;

    public double RampEndC { get; init; } = 80;

    public double HysteresisC { get; init; } = 2;

    public double EmergencyC { get; init; } = 90;

    public IReadOnlyList<CurvePoint>? Points { get; init; }

    public static CurveConfig Floor(int minDuty, double rampStartC, double rampEndC, int maxDuty, double hysteresisC, double emergencyC = 90)
    {
        return new CurveConfig
        {
            MinDuty = minDuty,
            MaxDuty = maxDuty,
            RampStartC = rampStartC,
            RampEndC = rampEndC,
            HysteresisC = hysteresisC,
            EmergencyC = emergencyC
        };
    }
}
