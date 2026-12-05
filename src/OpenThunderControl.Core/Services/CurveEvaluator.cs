using OpenThunderControl.Models;

namespace OpenThunderControl.Services;

public static class CurveEvaluator
{
    public static void Validate(CurveConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        RequireFinite(config.RampStartC, nameof(config.RampStartC));
        RequireFinite(config.RampEndC, nameof(config.RampEndC));
        RequireFinite(config.HysteresisC, nameof(config.HysteresisC));
        RequireFinite(config.EmergencyC, nameof(config.EmergencyC));

        if (config.MinDuty is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "MinDuty must be 0..100.");
        }

        if (config.MaxDuty is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "MaxDuty must be 0..100.");
        }

        if (config.MinDuty > config.MaxDuty)
        {
            throw new ArgumentException("MinDuty must be less than or equal to MaxDuty.", nameof(config));
        }

        if (config.RampEndC <= config.RampStartC)
        {
            throw new ArgumentException("RampEndC must be greater than RampStartC.", nameof(config));
        }

        if (config.HysteresisC < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "HysteresisC must be >= 0.");
        }

        if (config.EmergencyC <= config.RampEndC)
        {
            throw new ArgumentException("EmergencyC must be greater than RampEndC.", nameof(config));
        }

        if (config.Points is { Count: > 0 })
        {
            IReadOnlyList<CurvePoint> points = config.Points;
            for (int i = 0; i < points.Count; i++)
            {
                CurvePoint point = points[i];
                RequireFinite(point.TemperatureC, "Curve point temperature");
                if (point.DutyPercent is < 0 or > 100)
                {
                    throw new ArgumentOutOfRangeException(nameof(config), "Curve point duty must be 0..100.");
                }

                if (i > 0 && point.TemperatureC <= points[i - 1].TemperatureC)
                {
                    throw new ArgumentException("Curve points must be strictly increasing in temperature.", nameof(config));
                }
            }
        }
    }

    public static int Evaluate(CurveConfig config, double temperatureC, int previousDuty)
    {
        Validate(config);

        if (temperatureC >= config.EmergencyC)
        {
            return 100;
        }

        int raw = config.Points is { Count: > 0 }
            ? EvaluatePoints(config.Points, temperatureC)
            : EvaluateFloor(config, temperatureC);

        int clamped = Math.Clamp(raw, config.MinDuty, config.MaxDuty);

        if (config.HysteresisC <= 0 || previousDuty < 0)
        {
            return clamped;
        }

        if (Math.Abs(clamped - previousDuty) == 0)
        {
            return previousDuty;
        }

        // Hold the previous duty until temperature has moved by more than hysteresis
        // relative to the temperature that would produce previousDuty on the raw curve.
        double previousTemp = TemperatureForDuty(config, previousDuty);
        if (Math.Abs(temperatureC - previousTemp) < config.HysteresisC)
        {
            return previousDuty;
        }

        return clamped;
    }

    private static int EvaluateFloor(CurveConfig config, double temperatureC)
    {
        if (temperatureC <= config.RampStartC)
        {
            return config.MinDuty;
        }

        if (temperatureC >= config.RampEndC)
        {
            return config.MaxDuty;
        }

        double t = (temperatureC - config.RampStartC) / (config.RampEndC - config.RampStartC);
        return (int)Math.Round(config.MinDuty + (t * (config.MaxDuty - config.MinDuty)));
    }

    private static int EvaluatePoints(IReadOnlyList<CurvePoint> points, double temperatureC)
    {
        if (temperatureC <= points[0].TemperatureC)
        {
            return points[0].DutyPercent;
        }

        if (temperatureC >= points[^1].TemperatureC)
        {
            return points[^1].DutyPercent;
        }

        for (int i = 1; i < points.Count; i++)
        {
            CurvePoint high = points[i];
            if (temperatureC > high.TemperatureC)
            {
                continue;
            }

            CurvePoint low = points[i - 1];
            double span = high.TemperatureC - low.TemperatureC;
            double t = span <= 0 ? 1 : (temperatureC - low.TemperatureC) / span;
            return (int)Math.Round(low.DutyPercent + (t * (high.DutyPercent - low.DutyPercent)));
        }

        return points[^1].DutyPercent;
    }

    private static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(CurveConfig), $"{name} must be a finite number.");
        }
    }

    private static double TemperatureForDuty(CurveConfig config, int duty)
    {
        if (config.Points is { Count: > 0 })
        {
            return TemperatureForDuty(config.Points, duty);
        }

        if (duty <= config.MinDuty)
        {
            return config.RampStartC;
        }

        if (duty >= config.MaxDuty)
        {
            return config.RampEndC;
        }

        double ratio = (duty - config.MinDuty) / (double)(config.MaxDuty - config.MinDuty);
        return config.RampStartC + (ratio * (config.RampEndC - config.RampStartC));
    }

    private static double TemperatureForDuty(IReadOnlyList<CurvePoint> points, int duty)
    {
        for (int i = 1; i < points.Count; i++)
        {
            CurvePoint high = points[i];
            CurvePoint low = points[i - 1];
            int lo = Math.Min(low.DutyPercent, high.DutyPercent);
            int hi = Math.Max(low.DutyPercent, high.DutyPercent);
            if (duty < lo || duty > hi)
            {
                continue;
            }

            int span = high.DutyPercent - low.DutyPercent;
            double t = span == 0 ? 1 : (duty - low.DutyPercent) / (double)span;
            return low.TemperatureC + (t * (high.TemperatureC - low.TemperatureC));
        }

        if (Math.Abs(duty - points[0].DutyPercent) <= Math.Abs(duty - points[^1].DutyPercent))
        {
            return points[0].TemperatureC;
        }

        return points[^1].TemperatureC;
    }
}
