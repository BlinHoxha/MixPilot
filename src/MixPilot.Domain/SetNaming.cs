using System.Globalization;

namespace MixPilot.Domain;

/// <summary>Metadata-only naming. Never changes a plan or requires a provider.</summary>
public static class SetNaming
{
    public const int MaximumLength = 150;

    public static string Build(SetRequirements? requirements, IEnumerable<Track>? selectedTracks,
        string? profileName = null, IEnumerable<string>? existingNames = null)
    {
        string duration = (Math.Max(0, requirements?.DurationSeconds ?? 0) / 60)
            .ToString(CultureInfo.InvariantCulture) + " min";
        try
        {
            var tracks = selectedTracks?.ToArray() ?? [];
            string style = Dominant(tracks.Select(t => t.Subgenre).ToArray()) ??
                Clean(requirements?.Genre) ?? Dominant(tracks.Select(t => t.Genre).ToArray()) ?? "Mixed";
            string? shape = Clean(profileName) ?? (requirements?.EnergyTargets is not null ? "Custom journey" :
                requirements?.EnergyCurve switch
                {
                    EnergyCurve.GradualBuild => "Progressive build",
                    EnergyCurve.Wave => "Wave",
                    EnergyCurve.PeakAndCooldown => "Peak & cooldown",
                    EnergyCurve.HighEnergy => "High energy",
                    EnergyCurve.WarmUp => "Warm-up",
                    _ => null
                });
            string? mood = Clean(requirements?.Mood);
            var names = new HashSet<string>(existingNames ?? [], StringComparer.Ordinal);
            for (long number = 1; ; number++)
            {
                string suffix = number == 1 ? "" : " (" + number.ToString(CultureInfo.InvariantCulture) + ")";
                string name = requirements is null ? "MixPilot set - " + duration + suffix :
                    Compose(style, mood, shape, duration, suffix);
                if (!names.Contains(name)) return name;
            }
        }
        catch
        {
            // Bad or unavailable naming metadata must never prevent generation/saving.
            return "MixPilot set - " + duration;
        }
    }

    private static string? Dominant(string?[] values) => values.Select(Clean).Where(v => v is not null)
        .GroupBy(v => v!, StringComparer.OrdinalIgnoreCase)
        .Where(g => g.Count() * 2L >= values.Length)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        // Ordinal-minimum spelling makes casing independent of catalog/track order.
        .Select(g => g.Order(StringComparer.Ordinal).First()).FirstOrDefault();

    private static string? Clean(string? value)
    {
        if (value is null) return null;
        string clean = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean;
    }

    private static string Compose(string style, string? mood, string? shape, string duration, string suffix)
    {
        // Reserve duration, separators and suffix before shortening the descriptive parts.
        mood = Shorten(mood ?? "", 100);
        int budget = MaximumLength - duration.Length - suffix.Length - (shape is null ? 3 : 6)
            - (mood.Length == 0 ? 0 : mood.Length + 1);
        int styleBudget = shape is null ? budget : Math.Min(style.Length, Math.Max(budget / 2, budget - shape.Length));
        style = Shorten(style, styleBudget);
        shape = shape is null ? null : Shorten(shape, budget - style.Length);
        return (mood.Length == 0 ? "" : mood + " ") + style + " - " +
            (string.IsNullOrEmpty(shape) ? "" : shape + " - ") + duration + suffix;
    }

    private static string Shorten(string value, int length)
    {
        length = Math.Clamp(length, 0, value.Length);
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length].TrimEnd();
    }
}
