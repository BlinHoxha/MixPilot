namespace MixPilot.Domain;

public sealed record EnergyCurvePreset(EnergyCurve Curve, string Label, bool Exact, EnergyPoint[] Points);

public static class EnergyCurvePresets
{
    public static IReadOnlyList<EnergyCurvePreset> All() =>
    [
        new(EnergyCurve.GradualBuild, "Progressive build", true, [new(0, 3), new(1, 9)]),
        new(EnergyCurve.Wave, "Wave", false, Enumerable.Range(0, 12).Select(i =>
        {
            double at = Math.Round(i / 11.0, 2);
            return new EnergyPoint(at, Math.Round(DjEngine.TargetEnergy(EnergyCurve.Wave, at), 2));
        }).ToArray()),
        new(EnergyCurve.PeakAndCooldown, "Peak & cooldown", true, [new(0, 3), new(0.7, 9), new(1, 4)]),
        new(EnergyCurve.HighEnergy, "High energy", true, [new(0, 8.5), new(1, 8.5)]),
        new(EnergyCurve.WarmUp, "Warm-up", true, [new(0, 2), new(1, 5)])
    ];
}
