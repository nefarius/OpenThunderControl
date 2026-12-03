using OpenThunderControl.Models;
using OpenThunderControl.Services;

namespace OpenThunderControl.Tests;

public sealed class CurveEvaluatorTests
{
    [Fact]
    public void FloorHoldsMinBelowRampStart()
    {
        CurveConfig config = CurveConfig.Floor(35, 60, 80, 100, 0);
        Assert.Equal(35, CurveEvaluator.Evaluate(config, 40, -1));
        Assert.Equal(35, CurveEvaluator.Evaluate(config, 60, -1));
    }

    [Fact]
    public void FloorInterpolatesAcrossRamp()
    {
        CurveConfig config = CurveConfig.Floor(30, 60, 80, 90, 0);
        Assert.Equal(60, CurveEvaluator.Evaluate(config, 70, -1));
    }

    [Fact]
    public void FloorReachesMaxAtRampEnd()
    {
        CurveConfig config = CurveConfig.Floor(30, 60, 80, 90, 0);
        Assert.Equal(90, CurveEvaluator.Evaluate(config, 80, -1));
        Assert.Equal(90, CurveEvaluator.Evaluate(config, 85, -1));
    }

    [Fact]
    public void EmergencyForces100()
    {
        CurveConfig config = CurveConfig.Floor(30, 60, 80, 90, 0, emergencyC: 90);
        Assert.Equal(100, CurveEvaluator.Evaluate(config, 90, 40));
        Assert.Equal(100, CurveEvaluator.Evaluate(config, 95, 40));
    }

    [Fact]
    public void HysteresisHoldsPreviousDuty()
    {
        CurveConfig config = CurveConfig.Floor(30, 60, 80, 100, hysteresisC: 3);
        int first = CurveEvaluator.Evaluate(config, 70, -1);
        Assert.Equal(65, first);
        Assert.Equal(65, CurveEvaluator.Evaluate(config, 71, first));
        Assert.NotEqual(65, CurveEvaluator.Evaluate(config, 75, first));
    }

    [Fact]
    public void CustomPointsInterpolate()
    {
        CurveConfig config = new()
        {
            MinDuty = 0,
            MaxDuty = 100,
            RampStartC = 40,
            RampEndC = 80,
            EmergencyC = 95,
            HysteresisC = 0,
            Points =
            [
                new CurvePoint(40, 20),
                new CurvePoint(70, 50),
                new CurvePoint(90, 80)
            ]
        };

        Assert.Equal(20, CurveEvaluator.Evaluate(config, 30, -1));
        Assert.Equal(35, CurveEvaluator.Evaluate(config, 55, -1));
        Assert.Equal(80, CurveEvaluator.Evaluate(config, 90, -1));
    }

    [Fact]
    public void RejectsInvalidCurves()
    {
        Assert.Throws<ArgumentException>(() => CurveEvaluator.Validate(new CurveConfig { MinDuty = 80, MaxDuty = 20, RampStartC = 50, RampEndC = 80, EmergencyC = 90 }));
        Assert.Throws<ArgumentException>(() => CurveEvaluator.Validate(new CurveConfig { RampStartC = 80, RampEndC = 60, EmergencyC = 90 }));
        Assert.Throws<ArgumentException>(() => CurveEvaluator.Validate(new CurveConfig
        {
            RampStartC = 40,
            RampEndC = 80,
            EmergencyC = 90,
            Points = [new CurvePoint(70, 40), new CurvePoint(50, 60)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => CurveEvaluator.Validate(new CurveConfig
        {
            RampStartC = 40,
            RampEndC = 80,
            EmergencyC = 90,
            Points = [new CurvePoint(40, 200)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => CurveEvaluator.Validate(new CurveConfig
        {
            RampStartC = double.NaN,
            RampEndC = 80,
            EmergencyC = 90
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => CurveEvaluator.Validate(new CurveConfig
        {
            RampStartC = 40,
            RampEndC = 80,
            EmergencyC = 90,
            HysteresisC = double.PositiveInfinity
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => CurveEvaluator.Validate(new CurveConfig
        {
            RampStartC = 40,
            RampEndC = 80,
            EmergencyC = 90,
            Points = [new CurvePoint(double.NegativeInfinity, 20)]
        }));
    }

    [Fact]
    public void HysteresisHandlesDecreasingDutyPoints()
    {
        CurveConfig config = new()
        {
            MinDuty = 0,
            MaxDuty = 100,
            RampStartC = 40,
            RampEndC = 90,
            EmergencyC = 100,
            HysteresisC = 3,
            Points =
            [
                new CurvePoint(40, 80),
                new CurvePoint(70, 50),
                new CurvePoint(90, 20)
            ]
        };

        int first = CurveEvaluator.Evaluate(config, 55, -1);
        Assert.Equal(65, first);
        Assert.Equal(65, CurveEvaluator.Evaluate(config, 56, first));
        Assert.NotEqual(65, CurveEvaluator.Evaluate(config, 62, first));
    }
}
