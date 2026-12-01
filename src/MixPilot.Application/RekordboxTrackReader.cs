using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application;

public sealed record RekordboxTrack(CreateTrackRequest Metadata, string? SourceUrl);
public sealed record RekordboxCollection(IReadOnlyList<RekordboxTrack> Tracks, int SkippedInvalidCount);

/// <summary>Reads collection metadata only. Locations are never resolved or opened.</summary>
public static partial class RekordboxTrackReader
{
    private static readonly Regex EnergyPattern = new(@"\benergy\s*[:\-]?\s*(10|[1-9])\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly IReadOnlyDictionary<string, string> ClassicKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ABM"] = "1A", ["G#M"] = "1A", ["EBM"] = "2A", ["D#M"] = "2A",
        ["BBM"] = "3A", ["A#M"] = "3A", ["FM"] = "4A", ["CM"] = "5A", ["GM"] = "6A",
        ["DM"] = "7A", ["AM"] = "8A", ["EM"] = "9A", ["BM"] = "10A",
        ["F#M"] = "11A", ["GBM"] = "11A", ["DBM"] = "12A", ["C#M"] = "12A",
        ["B"] = "1B", ["F#"] = "2B", ["GB"] = "2B", ["DB"] = "3B", ["C#"] = "3B",
        ["AB"] = "4B", ["G#"] = "4B", ["EB"] = "5B", ["D#"] = "5B", ["BB"] = "6B",
        ["A#"] = "6B", ["F"] = "7B", ["C"] = "8B", ["G"] = "9B", ["D"] = "10B",
        ["A"] = "11B", ["E"] = "12B"
    };

    public static async Task<RekordboxCollection> Read(Stream input, CancellationToken ct = default)
    {
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            IgnoreComments = true, IgnoreProcessingInstructions = true, CloseInput = false
        });
        var tracks = new List<RekordboxTrack>();
        int count = 0, invalid = 0;
        bool foundCollection = false, inCollection = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (await reader.MoveToContentAsync() != XmlNodeType.Element || reader.Name != "DJ_PLAYLISTS")
                throw Invalid("Expected a DJ_PLAYLISTS root element.");
            await reader.ReadAsync();
            while (!reader.EOF)
            {
                ct.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (reader.Depth == 1 && reader.Name == "COLLECTION")
                    {
                        if (foundCollection) throw Invalid("Expected one COLLECTION element.");
                        foundCollection = true;
                        inCollection = !reader.IsEmptyElement;
                    }
                    else if (inCollection && reader.Depth == 2 && reader.Name == "TRACK")
                    {
                        if (++count > 5000) throw Invalid("A Rekordbox import is limited to 5,000 tracks.");
                        var track = Map(reader);
                        if (track is null) invalid++;
                        else tracks.Add(track);
                        await reader.SkipAsync();
                        continue;
                    }
                    else
                    {
                        // Ignore track children, playlist references and all unrelated metadata.
                        await reader.SkipAsync();
                        continue;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == 1 && reader.Name == "COLLECTION")
                    inCollection = false;
                await reader.ReadAsync();
            }
        }
        catch (XmlException) { throw Invalid($"Invalid XML near collection track {count + 1}."); }
        if (!foundCollection) throw Invalid("Expected a COLLECTION element.");
        return new(tracks, invalid);
    }

    private static RekordboxTrack? Map(XmlReader reader)
    {
        string Value(string name) => reader.GetAttribute(name)?.Trim() ?? "";
        if (!int.TryParse(Value("TotalTime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration)) return null;
        decimal? bpm = decimal.TryParse(Value("AverageBpm"), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var parsedBpm) && parsedBpm is >= 20 and <= 300 ? parsedBpm : null;
        var request = new CreateTrackRequest
        {
            Title = Value("Name"), Artist = Value("Artist"), Version = Value("Mix"), DurationSeconds = duration,
            Bpm = bpm, MusicalKey = ParseKey(Value("Tonality")), Energy = ParseEnergy(Value("Comments")),
            Genre = Value("Genre"), Album = Value("Album"), Label = Value("Label"), AuthorizationConfirmed = true
        };
        if (!Validator.TryValidateObject(request, new ValidationContext(request), [], true)) return null;
        var location = Value("Location");
        return new(request, location.Length is > 0 and <= 2048 ? location : null);
    }

    public static string? ParseKey(string? value)
    {
        string key = (value ?? "").Trim().ToUpperInvariant();
        var wheel = WheelKey().Match(key);
        if (wheel.Success)
        {
            int number = int.Parse(wheel.Groups[1].Value, CultureInfo.InvariantCulture);
            char kind = wheel.Groups[2].Value[0];
            return kind is 'A' or 'B' ? key : $"{((number + 6) % 12) + 1}{(kind == 'M' ? 'A' : 'B')}";
        }
        if (key.EndsWith("MINOR", StringComparison.Ordinal)) key = key[..^5].TrimEnd() + "M";
        else if (key.EndsWith("MIN", StringComparison.Ordinal)) key = key[..^3].TrimEnd() + "M";
        return ClassicKeys.GetValueOrDefault(key);
    }

    public static int? ParseEnergy(string? comments)
    {
        var match = EnergyPattern.Match(comments ?? "");
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    [GeneratedRegex(@"^([1-9]|1[0-2])([ABMD])$", RegexOptions.CultureInvariant)]
    private static partial Regex WheelKey();

    private static RuleViolation Invalid(string message) => new("rekordbox_invalid", message, 400);
}
