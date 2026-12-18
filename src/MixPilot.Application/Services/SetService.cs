using System.Text.Json;
using Framework.Contracts.Pagination;
using Microsoft.Extensions.Logging;
using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Services;

public sealed class SetService(ISetRepository repository, ITrackRepository trackRepository, DjEngine engine,
    ILogger<SetService> logger, TimeProvider clock, IEnergyProfileService energyProfiles, ILibraryInsightsRepository history)
    : MixPilotService<DjSet, ISetRepository>(repository, logger, clock), ISetService
{
    public async Task<SetJourneysResponse> Journeys(SetRequirementsRequest request, CancellationToken ct)
    {
        request = await energyProfiles.Resolve(request, ct);
        var catalog = await TrackCatalog.Load(trackRepository, ct);
        var requirements = request.Domain();
        var now = Clock.GetUtcNow();
        var journeys = engine.GenerateJourneys(catalog.Select(t => t.Snapshot()), requirements, now,
            await History(requirements, catalog, null, now, ct));
        var best = journeys[0].Plan;
        var bestIds = best.Tracks.Select(t => t.Track.Id).ToHashSet();
        var bestHealth = SetHealth.Evaluate(best);
        var drafts = new List<SetJourneyResponse>();
        foreach (var journey in journeys)
        {
            var plan = journey.Plan;
            var ids = plan.Tracks.Select(t => t.Track.Id).ToArray();
            int shared = ids.Count(bestIds.Contains);
            double overlap = shared / (double)Math.Max(bestIds.Count, ids.Length);
            var health = journey.Variant == "best" ? bestHealth : SetHealth.Evaluate(plan);
            string label = journey.Variant switch { "opening" => "Different opening", "path" => "Different path", _ => "Best match" };
            string TrackName(PlannedTrack t) => $"{t.Track.Artist} — {t.Track.Title}";
            string description = journey.Variant switch
            {
                "opening" => ids[0] == best.Tracks[0].Track.Id ? "No different opening fits the current requirements." :
                    $"Opens with {TrackName(plan.Tracks[0])} instead of {TrackName(best.Tracks[0])}",
                "path" => $"Avoids {bestIds.Count - shared} of the best draft's tracks",
                _ => "Highest-ranked greedy draft for the current requirements."
            };
            var notes = new List<string>();
            if (journey.Variant != "best" && overlap > 0.6)
                notes.Add(FormattableString.Invariant($"Shares {Math.Round(overlap * 100)}% of its tracks with Best match (small library)"));
            if (bestHealth.Score - health.Score is > 10)
                notes.Add($"Scores {bestHealth.Score - health.Score} points below Best match");
            var same = drafts.FirstOrDefault(d => d.Tracks.Select(t => t.TrackId).SequenceEqual(ids));
            if (same is not null) notes.Add($"Same as {same.Label}");
            drafts.Add(new(journey.Variant, label, description, plan.Tracks.Select(t => t.Response()).ToArray(),
                plan.DurationSeconds, plan.Warnings, health.Score, health.Grade,
                health.SubScores.Select(s => new SetHealthSubScoreResponse(s.Name, s.Score, s.Weight, s.Explanation)).ToArray(),
                Math.Round(overlap, 2), notes) { Rediscovery = plan.Rediscovery.Response() });
        }
        return new(drafts);
    }

    public async Task<SetEligibilityResponse> Eligibility(SetRequirementsRequest request, CancellationToken ct)
    {
        request = await energyProfiles.Resolve(request, ct);
        var result = DjEngine.DiagnoseEligibility((await TrackCatalog.Load(trackRepository, ct)).Select(t => t.Snapshot()),
            request.Domain(), Clock.GetUtcNow());
        return new(result.LibraryCount, result.Steps.Select(s => new SetEligibilityStep(s.Filter, s.Description, s.RemainingCount)).ToArray(),
            result.EligibleCount, result.BlockingFilter);
    }

    public async Task Delete(Guid id, int revision, CancellationToken ct)
    {
        var set = await Require(id, ct);
        CheckRevision(set, revision);
        await EntityRepository.DeleteWithJobLinks(set, ct);
    }

    public async Task<SetResponse> Generate(GenerateSetRequest request, CancellationToken ct)
    {
        var requirements = await energyProfiles.Resolve(request.Requirements, ct);
        var catalog = await TrackCatalog.Load(trackRepository, ct);
        var domain = requirements.Domain();
        var now = Clock.GetUtcNow();
        var plan = engine.GenerateVariant(catalog.Select(t => t.Snapshot()), domain, now, request.Variant,
            await History(domain, catalog, null, now, ct));
        plan = plan with { Origin = request.Variant is null ? new("generated") : new("journey", request.Variant) };
        string name;
        if (!string.IsNullOrWhiteSpace(request.Name)) name = request.Name.Trim();
        else
        {
            var selected = plan.Tracks.Select(t => t.Track.Id).ToHashSet();
            var namingTracks = catalog.Where(t => selected.Contains(t.Id)).ToArray();
            try
            {
                string? profileName = request.Requirements.EnergyProfileId is { } profileId
                    ? (await energyProfiles.Get(profileId, ct)).Name : null;
                name = SetNaming.Build(plan.Requirements, namingTracks, profileName, await EntityRepository.Names(ct));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Set naming metadata unavailable; using a deterministic fallback.");
                name = SetNaming.Build(plan.Requirements, namingTracks);
            }
        }
        var set = new DjSet { Id = Guid.NewGuid(), Name = name };
        AddVersion(set, plan); await PersistNew(set, ct);
        return Response(set, set.Versions.Single(), plan);
    }

    public async Task<SetResponse> Rename(Guid id, RenameSetRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 150 ||
            request.Name.Any(char.IsControl) || request.ExpectedRevision < 1)
            throw new RuleViolation("validation_failed", "Name must be 1-150 characters and contain no control characters.", 400);
        var set = await Require(id, ct);
        CheckRevision(set, request.ExpectedRevision);
        var latest = set.Versions.MaxBy(v => v.Number)!;
        set.Name = request.Name.Trim();
        Touch(set);
        await PersistChanges(ct);
        return Response(set, latest, Read(latest));
    }

    public async Task<SetResponse> Get(Guid id, int? version, CancellationToken ct)
    {
        var set = await Require(id, ct);
        var selected = version is null ? set.Versions.MaxBy(v => v.Number)! : set.Versions.SingleOrDefault(v => v.Number == version) ?? throw Missing();
        return Response(set, selected, Read(selected));
    }

    public async Task<SetHealthResponse> Health(Guid id, int? version, CancellationToken ct)
    {
        var set = await Require(id, ct);
        var selected = version is null ? set.Versions.MaxBy(v => v.Number)! : set.Versions.SingleOrDefault(v => v.Number == version) ?? throw Missing();
        var health = SetHealth.Evaluate(Read(selected));
        return new(set.Id, selected.Number, health.Score, health.Grade,
            new(SetHealth.HarmonicWeight, SetHealth.EnergyWeight, SetHealth.BpmWeight, SetHealth.DiversityWeight),
            health.SubScores.Select(s => new SetHealthSubScoreResponse(s.Name, s.Score, s.Weight, s.Explanation)).ToArray(),
            health.Transitions.Select(t => new SetHealthTransitionResponse(t.Position, t.FromTrackId, t.ToTrackId,
                t.FromKey, t.ToKey, t.Harmonic, t.KeyReason, t.BpmDelta, t.Bpm, t.EnergyDelta, t.Transition, t.Flags)).ToArray(),
            health.Warnings, health.Tracks.Select(t => new SetHealthTrackResponse(t.Position, t.TrackId, t.Energy, t.TargetEnergy)).ToArray());
    }

    public async Task<SetExportResponse> Export(Guid id, SetExportFormat format, int? version, CancellationToken ct)
    {
        var set = await Require(id, ct);
        var number = version ?? set.ApprovedVersion ?? set.Versions.Max(v => v.Number);
        var selected = set.Versions.SingleOrDefault(v => v.Number == number) ?? throw Missing();
        return SetExportBuilder.Build(set.Id, set.Name, selected.Number, Read(selected), format);
    }

    public async Task<SetAlternativesResponse> Alternatives(Guid id, int position, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 25)
            throw new RuleViolation("validation_failed", "Limit must be between 1 and 25.", 400);
        var set = await Require(id, ct);
        var version = set.Versions.MaxBy(v => v.Number)!;
        var plan = Read(version);
        var ranked = engine.RankAlternatives(plan, position,
            (await TrackCatalog.Load(trackRepository, ct)).Select(t => t.Snapshot()), Clock.GetUtcNow(), limit, out var current);
        var baseline = SetHealth.Evaluate(plan);
        static SetAlternativeResponse Map(RankedAlternative c, HealthPrediction prediction) => new(c.Track.Id, c.Track.Artist, c.Track.Title,
            c.Track.Version, c.Track.DurationSeconds, c.Track.Bpm, c.Track.MusicalKey, c.Track.Energy,
            c.Track.Genre, c.Score, c.Transition, c.EnergyFit, c.DurationFit, c.Reasons)
        { HealthScore = prediction.Score, HealthDelta = prediction.Delta };
        return new(set.Id, version.Number, position, plan.Tracks.Single(t => t.Position == position).Track.Id,
            ranked.Select(c => Map(c, SetHealth.PredictReplacement(plan, position, c.Track).CompareTo(baseline))).ToArray())
        { Current = current is null ? null : Map(current, baseline.CompareTo(baseline)) };
    }

    public async Task<PageResponse<SetSummaryResponse>> Search(PageQuery query, CancellationToken ct)
    {
        var page = await EntityRepository.Search(query, ct);
        return PageResponse<SetSummaryResponse>.Create(page.Items.Select(s => new SetSummaryResponse(s.Id, s.Name, s.Revision, s.UpdatedAt)), page.PageNumber, page.PageSize, page.TotalCount);
    }

    public async Task<IReadOnlyList<SetVersionResponse>> Versions(Guid id, CancellationToken ct)
    {
        var set = await Require(id, ct);
        return set.Versions.OrderByDescending(v => v.Number).Select(v => new SetVersionResponse(v.Number, v.CreatedAt)
        {
            Status = Status(set, v), ApprovedAt = v.ApprovedAt, Origin = Read(v).Origin.Response()
        }).ToArray();
    }

    public async Task<SetResponse> Approve(Guid id, int version, ApproveSetVersionRequest request, CancellationToken ct)
    {
        var set = await Require(id, ct);
        var selected = set.Versions.SingleOrDefault(v => v.Number == version) ?? throw Missing();
        CheckRevision(set, request.ExpectedRevision);
        var plan = Read(selected);
        if (set.ApprovedVersion == version) return Response(set, selected, plan);

        var now = Clock.GetUtcNow();
        foreach (var planned in plan.Tracks)
        {
            var track = await trackRepository.GetById(planned.Track.Id, false, ct);
            if (track is null || !DjEngine.IsEligible(track.Snapshot(), plan.Requirements, now))
                throw new RuleViolation("track_ineligible", "A track no longer satisfies the set requirements or rights.");
        }

        Touch(set);
        set.ApprovedVersion = version;
        selected.ApprovedAt ??= now;
        await PersistChanges(ct);
        return Response(set, selected, plan);
    }

    public async Task<SetResponse> Regenerate(Guid id, RegenerateSetRequest request, CancellationToken ct)
    {
        var set = await Require(id, ct); CheckRevision(set, request.ExpectedRevision);
        var latest = Read(set.Versions.MaxBy(v => v.Number)!);
        var requirements = await energyProfiles.Resolve(request.Requirements, ct);
        var catalog = await TrackCatalog.Load(trackRepository, ct);
        var domain = requirements.Domain();
        var now = Clock.GetUtcNow();
        // The set being regenerated is left out of its own history.
        var plan = engine.Generate(catalog.Select(t => t.Snapshot()), domain, now, latest.Tracks,
            await History(domain, catalog, id, now, ct));
        return await SaveVersion(set, plan with { Origin = new("regenerated") }, ct);
    }

    public async Task<SetResponse> Edit(Guid id, EditSetRequest request, CancellationToken ct)
    {
        var set = await Require(id, ct); CheckRevision(set, request.ExpectedRevision);
        var hint = request.Origin;
        if (hint is not null && (hint.Kind is not ("manual-edit" or "suggestion-accepted") ||
            hint.PredictedHealth is < 0 or > 100 ||
            (hint.Kind == "suggestion-accepted" && (hint.Position is null or < 1 || hint.Position > request.OrderedTrackIds.Length))))
            throw new RuleViolation("validation_failed", "Origin must be manual-edit or suggestion-accepted; suggestions require a position in the new order and predicted health between 0 and 100.", 400);
        var current = Read(set.Versions.MaxBy(v => v.Number)!);
        if (request.OrderedTrackIds.Distinct().Count() != request.OrderedTrackIds.Length ||
            request.LockedTrackIds.Distinct().Count() != request.LockedTrackIds.Length ||
            request.LockedTrackIds.Except(request.OrderedTrackIds).Any())
            throw new RuleViolation("invalid_track_order", "Track IDs must be unique; every locked track must be in the set.");
        var tracks = new List<PlannedTrack>();
        foreach (var trackId in request.OrderedTrackIds)
        {
            var track = await trackRepository.GetById(trackId, false, ct) ?? throw Missing();
            if (!DjEngine.IsEligible(track.Snapshot(), current.Requirements, Clock.GetUtcNow()))
                throw new RuleViolation("track_ineligible", "A selected track does not satisfy the set requirements or rights.");
            var snapshot = track.Snapshot();
            tracks.Add(new(tracks.Count + 1, snapshot, request.LockedTrackIds.Contains(trackId),
                Math.Round(DjEngine.Compatibility(tracks.LastOrDefault()?.Track, snapshot), 3), ["Manually selected order."]));
        }
        int duration = tracks.Sum(t => t.Track.DurationSeconds);
        string[] warnings = Math.Abs(duration - current.Requirements.DurationSeconds) > current.Requirements.DurationSeconds * 0.1
            ? ["The manually edited duration differs from the target by more than 10%."] : [];
        var plan = new SetPlan(current.Requirements, tracks.ToArray(), warnings);
        plan = plan with { Origin = hint?.Kind == "suggestion-accepted"
            ? new("suggestion-accepted", Position: hint.Position, PredictedHealth: hint.PredictedHealth,
                ActualHealth: SetHealth.Evaluate(plan).Score)
            : new("manual-edit") };
        return await SaveVersion(set, plan, ct);
    }

    // Read only when the request asks for Rediscovery. The reads are the owner-filtered ones Library Intelligence uses.
    private async Task<RediscoveryHistory?> History(SetRequirements requirements, IReadOnlyList<Track> catalog, Guid? excludedSet,
        DateTimeOffset now, CancellationToken ct)
    {
        if (requirements.Rediscovery is not { } preference) return null;
        var builder = new LibraryUsageBuilder(new InsightParameters(preference.Scope, now, null, null, preference.ForgottenDays,
                preference.RecentImportDays),
            catalog.Select(t => new InsightTrack(t.Id, t.Artist, t.Title, t.Version, t.Genre, t.Subgenre, t.CreatedAt)).ToArray());
        await foreach (var set in history.StreamCountedSets(preference.Scope, LibraryInsightService.BatchSize, ct))
            if (set.SetId != excludedSet) builder.AddSet(set);
        return RediscoveryRules.Classify(builder.Build(), preference.Categories);
    }

    private async Task<SetResponse> SaveVersion(DjSet set, SetPlan plan, CancellationToken ct)
    {
        set.Revision++; set.UpdatedAt = Clock.GetUtcNow(); AddVersion(set, plan);
        await PersistChanges(ct); return Response(set, set.Versions.MaxBy(v => v.Number)!, plan);
    }

    private void AddVersion(DjSet set, SetPlan plan) => set.Versions.Add(new()
    {
        SetId = set.Id, Number = set.Versions.Count + 1, CreatedAt = Clock.GetUtcNow(), PlanJson = JsonSerializer.Serialize(plan)
    });
    private static SetPlan Read(SetVersion version) => JsonSerializer.Deserialize<SetPlan>(version.PlanJson)!;
    private static SetVersionStatus Status(DjSet set, SetVersion version) =>
        set.ApprovedVersion == version.Number ? SetVersionStatus.Approved :
        version.ApprovedAt is not null ? SetVersionStatus.Superseded : SetVersionStatus.Draft;
    private static SetResponse Response(DjSet set, SetVersion version, SetPlan plan) =>
        set.Response(version, plan) with { Status = Status(set, version), ApprovedVersion = set.ApprovedVersion };
    private async Task<DjSet> Require(Guid id, CancellationToken ct) => await EntityRepository.GetById(id, true, ct) ?? throw Missing();
}

