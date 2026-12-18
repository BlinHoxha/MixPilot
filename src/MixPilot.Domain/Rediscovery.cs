using System.Text.Json.Serialization;

namespace MixPilot.Domain;

// Rediscovery (MP-REDISC-001): an opt-in preference for tracks that saved sets have neglected. It is derived from saved-set
// usage only: a track in a saved set is planned usage, never evidence that it was played.

public enum RediscoveryCategory { NeverUsed, RecentlyImported, Forgotten, Underused }
public enum RediscoveryStatus { Applied, NotApplied }
public enum RediscoveryReason { UnreadableHistory, NoMatchingTracks, ConstraintsPreventIt, HealthProtection }

public sealed record RediscoveryPreference(RediscoveryCategory[] Categories, InsightScope Scope, int ForgottenDays, int RecentImportDays);

public sealed record RediscoveryOutcome(RediscoveryStatus Status, RediscoveryReason? Reason, int MatchingEligibleTracks,
    int SelectedTracks, int? HealthScore, int? OrdinaryHealthScore);

/// <summary>Which tracks the requested categories match. <c>Complete</c> is false when a counted plan could not be read.</summary>
public sealed record RediscoveryHistory(bool Complete, IReadOnlyDictionary<Guid, RediscoveryCategory> Matches);

public static class RediscoveryRules
{
    /// <summary>A preferred track may replace the best candidate only when its score is at most this far below it.</summary>
    public const double Margin = 0.05;
    /// <summary>The preference is dropped when it would lower Set Health by more than this many points.</summary>
    public const int MaximumHealthDrop = 10;

    public static RediscoveryHistory Classify(LibraryUsage usage, IReadOnlyCollection<RediscoveryCategory> categories)
    {
        var matches = new Dictionary<Guid, RediscoveryCategory>();
        if (!usage.IsAuthoritative) return new(false, matches);
        foreach (var track in usage.Tracks)
        {
            RediscoveryCategory? category = track.Status switch
            {
                TrackUsageStatus.NeverUsed when track.RecentlyImported && categories.Contains(RediscoveryCategory.RecentlyImported)
                    => RediscoveryCategory.RecentlyImported,
                TrackUsageStatus.NeverUsed when categories.Contains(RediscoveryCategory.NeverUsed) => RediscoveryCategory.NeverUsed,
                TrackUsageStatus.Forgotten when categories.Contains(RediscoveryCategory.Forgotten) => RediscoveryCategory.Forgotten,
                TrackUsageStatus.Active when track.AllTimeSavedSetCount == 1 && categories.Contains(RediscoveryCategory.Underused)
                    => RediscoveryCategory.Underused,
                _ => null
            };
            if (category is { } value) matches[track.Track.Id] = value;
        }
        return new(true, matches);
    }

    public static string Explain(RediscoveryCategory category, int forgottenDays) => category switch
    {
        RediscoveryCategory.NeverUsed => "Rediscovery: not in any saved set.",
        RediscoveryCategory.RecentlyImported => "Rediscovery: recently imported and not in any saved set.",
        RediscoveryCategory.Forgotten => $"Rediscovery: not in a saved set for over {forgottenDays} days.",
        _ => "Rediscovery: in only one saved set."
    };

    public static SetPlan NotApplied(SetPlan ordinary, RediscoveryReason reason, int matching)
    {
        int? health = SetHealth.Evaluate(ordinary).Score;
        return ordinary with { Rediscovery = new(RediscoveryStatus.NotApplied, reason, matching, 0, health, health) };
    }

    /// <summary>Keeps the preferred plan only when it loses no more than the allowed quality against the ordinary one.</summary>
    public static SetPlan Choose(SetPlan ordinary, SetPlan preferred, IReadOnlyDictionary<Guid, RediscoveryCategory> matches, int matching)
    {
        double wanted = preferred.Requirements.DurationSeconds * 0.9;
        if (preferred.DurationSeconds < wanted && ordinary.DurationSeconds >= wanted)
            return NotApplied(ordinary, RediscoveryReason.ConstraintsPreventIt, matching);
        int? health = SetHealth.Evaluate(preferred).Score, baseline = SetHealth.Evaluate(ordinary).Score;
        if (health is { } after && baseline is { } before && before - after > MaximumHealthDrop)
            return NotApplied(ordinary, RediscoveryReason.HealthProtection, matching);
        int forgottenDays = preferred.Requirements.Rediscovery!.ForgottenDays;
        var tracks = preferred.Tracks.Select(t => !t.IsLocked && matches.TryGetValue(t.Track.Id, out var category)
            ? t with { Rediscovery = category, Reasons = [.. t.Reasons, Explain(category, forgottenDays)] }
            : t).ToArray();
        return preferred with
        {
            Tracks = tracks,
            Rediscovery = new(RediscoveryStatus.Applied, null, matching, tracks.Count(t => t.Rediscovery is not null), health, baseline)
        };
    }
}
