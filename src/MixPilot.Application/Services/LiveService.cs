using MixPilot.Application.Abstractions.Persistence;
using MixPilot.Application.Abstractions.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Services;

public sealed class LiveService(ITrackRepository tracks, DjEngine engine, TimeProvider clock) : ILiveService
{
    public async Task<LiveNextResponse> Next(LiveNextRequest request, CancellationToken ct)
    {
        var current = await tracks.GetById(request.CurrentTrackId, ct: ct)
            ?? throw new RuleViolation("not_found", "The requested resource was not found.", 404);
        var result = engine.RankNextTracks(current.Snapshot(), (await TrackCatalog.Load(tracks, ct)).Select(t => t.Snapshot()),
            new(request.Territory, request.PlayedTrackIds, request.EnergyDirection, request.BpmWindow,
                request.Genre, request.Limit), clock.GetUtcNow());
        return new(current.Id, request.EnergyDirection, result.EligibleCount, result.Items.Select(c =>
            new LiveNextItemResponse(c.Track.Id, c.Track.Artist, c.Track.Title, c.Track.Version,
                c.Track.DurationSeconds, c.Track.Bpm, c.Track.MusicalKey, c.Track.Energy, c.Track.Genre,
                c.Score, c.Transition, c.KeyReason, c.Reasons)).ToArray()) { DirectionFallback = result.DirectionFallback };
    }
}
