using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application;

public static class ContractMapping
{
    public static EnergyProfileResponse Response(this EnergyProfile p) => new(p.Id, p.Name,
        p.Points.Select(point => new EnergyPointRequest(point.At, point.Energy)).ToArray(),
        p.Revision, p.CreatedAt, p.UpdatedAt);

    public static SetRequirementsRequest WithEnergyPoints(this SetRequirementsRequest r, EnergyPoint[] points) => new()
    {
        DurationSeconds = r.DurationSeconds, MinBpm = r.MinBpm, MaxBpm = r.MaxBpm,
        Genre = r.Genre, Mood = r.Mood, HasVocals = r.HasVocals, EnergyCurve = r.EnergyCurve,
        Mode = r.Mode, Territory = r.Territory, ExcludedTrackIds = r.ExcludedTrackIds, Rediscovery = r.Rediscovery,
        EnergyTargets = points.Select(p => new EnergyPointRequest(p.At, p.Energy)).ToArray()
    };

    public static RightsResponse Response(this RightsProfile r) => new(r.CanReference, r.CanAnalyze,
        r.CanStream, r.CanDownload, r.CanTempoShift, r.CanKeyShift, r.CanMix, r.CanExportAudio,
        r.CanPublish, r.Territories, r.LicenseStart, r.LicenseEnd);

    public static TrackResponse Response(this Track t) => new(t.Id, t.Revision, t.Artist, t.Title, t.Version,
        t.DurationSeconds, t.Bpm, t.MusicalKey, t.Energy, t.Genre, t.Mood, t.HasVocals,
        (SourceType)t.Source, Availability(t.Source), t.SourceUrl, t.Rights.Response(), t.CreatedAt, t.UpdatedAt,
        t.Album, t.Label, t.ReleaseDate, t.Subgenre, t.Tags);

    public static string Availability(SourceKind source) => source == SourceKind.MyLibrary ? "registeredMetadata" : "externalReference";

    public static SetRequirements Domain(this SetRequirementsRequest r) => new(r.DurationSeconds,
        r.MinBpm, r.MaxBpm, r.Genre?.Trim(), r.Mood?.Trim(), r.HasVocals, (EnergyCurve)r.EnergyCurve,
        (SetMode)r.Mode, r.Territory, r.ExcludedTrackIds)
        {
            EnergyTargets = r.EnergyTargets?.Select(p => new EnergyPoint(p.At, p.Energy)).ToArray(),
            Rediscovery = r.Rediscovery is not { } preference ? null : new(
                preference.Categories.Order().Select(c => (RediscoveryCategory)c).ToArray(),
                preference.Scope == LibraryInsightScope.Approved ? InsightScope.Approved : InsightScope.Eligible,
                preference.ForgottenDays, preference.RecentImportDays)
        };

    public static SetRequirementsRequest Response(this SetRequirements r) => new()
    {
        DurationSeconds = r.DurationSeconds, MinBpm = r.MinBpm, MaxBpm = r.MaxBpm,
        Genre = r.Genre, Mood = r.Mood, HasVocals = r.HasVocals,
        EnergyCurve = (EnergyCurveType)r.EnergyCurve, Mode = (PlanningMode)r.Mode,
        EnergyTargets = r.EnergyTargets?.Select(p => new EnergyPointRequest(p.At, p.Energy)).ToArray(),
        Territory = r.Territory, ExcludedTrackIds = r.ExcludedTrackIds,
        Rediscovery = r.Rediscovery is not { } preference ? null : new()
        {
            Categories = preference.Categories.Select(c => (RediscoveryCategoryType)c).ToArray(),
            Scope = preference.Scope == InsightScope.Approved ? LibraryInsightScope.Approved : LibraryInsightScope.Eligible,
            ForgottenDays = preference.ForgottenDays, RecentImportDays = preference.RecentImportDays
        }
    };

    public static RediscoveryResponse? Response(this RediscoveryOutcome? o) => o is null ? null : new(
        (RediscoveryStatusType)o.Status, (RediscoveryReasonType?)o.Reason, "savedSets", o.Reason switch
        {
            RediscoveryReason.UnreadableHistory => "Rediscovery was not applied: some saved sets could not be read.",
            RediscoveryReason.NoMatchingTracks => "Rediscovery was not applied: no eligible track matches the selected categories.",
            RediscoveryReason.ConstraintsPreventIt => "Rediscovery was not applied: it could not meet the set's constraints.",
            RediscoveryReason.HealthProtection => "Rediscovery was not applied because musical quality would be reduced.",
            _ => "Rediscovery was applied, based on your saved sets."
        }, o.MatchingEligibleTracks, o.SelectedTracks, o.HealthScore, o.OrdinaryHealthScore);

    public static CollectionResponse Response(this Collection c) => new(c.Id, c.Revision, c.Name,
        c.Tracks.OrderBy(t => t.Position).Select(t => t.TrackId).ToArray());

    public static ProfileResponse Response(this DjProfile p) => new(p.Revision, p.DisplayName,
        p.PreferredGenre, p.MinBpm, p.MaxBpm, p.PreferVocals);

    public static SetResponse Response(this DjSet s, SetVersion v, SetPlan plan) => new(s.Id, s.Name,
        s.Revision, v.Number, plan.Requirements.Response(), plan.DurationSeconds,
        plan.Tracks.Select(p => p.Response()).ToArray(), plan.Warnings, v.CreatedAt)
        { Origin = plan.Origin.Response(), Rediscovery = plan.Rediscovery.Response() };

    public static VersionOriginResponse Response(this VersionOrigin? origin) => origin is null
        ? new("unknown") : new(origin.Kind, origin.Variant, origin.Position, origin.PredictedHealth, origin.ActualHealth);

    public static SetTrackResponse Response(this PlannedTrack p) => new(p.Position, p.Track.Id, p.Track.Artist,
            p.Track.Title, p.Track.Version, p.Track.DurationSeconds, p.Track.Bpm, p.Track.MusicalKey,
            p.Track.Energy, (SourceType)p.Track.Source, Availability(p.Track.Source), p.IsLocked,
            p.Compatibility, p.Reasons, p.Track.Rights.Response())
        { Rediscovery = (RediscoveryCategoryType?)p.Rediscovery };
}
