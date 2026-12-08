using System.ComponentModel.DataAnnotations;

namespace MixPilot.Contracts;

public static class EnergyPointsValidator
{
    public static IEnumerable<ValidationResult> Validate(EnergyPointRequest[] points, string member)
    {
        if (points.Length is < 2 or > 12)
        {
            yield return new($"{member} must contain 2 to 12 points.", [member]);
            yield break;
        }
        for (int i = 0; i < points.Length; i++)
        {
            var point = points[i];
            if (point is null || !double.IsFinite(point.At) || !double.IsFinite(point.Energy) ||
                point.At is < 0 or > 1 || point.Energy is < 1 or > 10 ||
                point.At != Math.Round(point.At, 2) || point.Energy != Math.Round(point.Energy, 2) ||
                (i == 0 && point.At != 0) || (i == points.Length - 1 && point.At != 1) ||
                (i > 0 && (points[i - 1] is null || point.At <= points[i - 1].At)))
                yield return new($"{member} must have increasing positions from 0 to 1 and energy from 1 to 10, with at most 2 decimals.", [member]);
        }
    }
}
