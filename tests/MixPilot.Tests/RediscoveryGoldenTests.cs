using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MixPilot.Domain;

namespace MixPilot.Tests;

/// <summary>Output without Rediscovery must not change. The expected digest was recorded from commit 33384d3, before the feature.</summary>
public sealed class RediscoveryGoldenTests
{
    private const string Recorded = "498652546CD4D2AE656FDF8DC02E437609ED8530C8DBDEB811FA3313D263B14C";
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static TrackSnapshot[] Library(int size)
    {
        var random = new Random(size);
        string[] genres = ["House", "Techno", "Trance", "Disco"];
        return Enumerable.Range(0, size).Select(i =>
        {
            var bytes = new byte[16]; random.NextBytes(bytes);
            string? key = random.Next(20) == 0 ? null : $"{random.Next(1, 13)}{(random.Next(2) == 0 ? 'A' : 'B')}";
            return new TrackSnapshot(new Guid(bytes), $"Artist {random.Next(12)}", $"Track {i}", "", random.Next(240, 421),
                random.Next(1100, 1400) / 10m, key, random.Next(2, 10), genres[random.Next(4)], "", false,
                SourceKind.MyLibrary, null, new RightsProfile { CanReference = true, CanMix = true });
        }).ToArray();
    }

    [Fact]
    public void Ordinary_generation_journeys_regeneration_and_errors_are_unchanged()
    {
        var engine = new DjEngine();
        var text = new StringBuilder();
        void Add(Func<object> action)
        {
            try { text.AppendLine(JsonSerializer.Serialize(action())); }
            catch (RuleViolation error) { text.AppendLine($"{error.Code}|{error.Message}|{error.StatusCode}"); }
        }
        foreach (int size in new[] { 3, 25, 120, 600 })
        {
            var library = Library(size);
            foreach (var curve in Enum.GetValues<EnergyCurve>())
            foreach (int duration in new[] { 900, 3600, 7200 })
            foreach (string? genre in new[] { null, "House" })
            {
                var requirements = new SetRequirements(duration, 100, 145, genre, null, null, curve, SetMode.Planning, "HU", []);
                Add(() => engine.Generate(library, requirements, Now));
                Add(() => engine.GenerateVariant(library, requirements, Now, "opening"));
                Add(() => engine.GenerateVariant(library, requirements, Now, "path"));
                Add(() => engine.GenerateJourneys(library, requirements, Now));
                Add(() =>
                {
                    var plan = engine.Generate(library, requirements, Now);
                    var locked = plan.Tracks.Select(t => t with { IsLocked = t.Position is 2 or 4 }).ToArray();
                    return engine.Generate(library, requirements with { DurationSeconds = duration + 600 }, Now, locked);
                });
            }
        }
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString().Replace("\r\n", "\n"))));
        Assert.Equal(Recorded, actual);
    }
}
