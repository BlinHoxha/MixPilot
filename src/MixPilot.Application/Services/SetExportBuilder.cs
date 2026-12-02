using System.Globalization;
using System.Text;
using System.Xml;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Application.Services;

/// <summary>Serializes saved metadata only; never resolves or opens a file location.</summary>
public static class SetExportBuilder
{
    public static SetExportResponse Build(Guid setId, string name, int version, SetPlan plan, SetExportFormat format)
    {
        var included = new List<(TrackSnapshot Track, string Path)>();
        var skipped = new List<SetExportSkippedTrack>();
        foreach (var item in plan.Tracks.OrderBy(t => t.Position))
        {
            var path = DecodeLocation(item.Track.SourceUrl);
            if (path is null) skipped.Add(new(item.Position, item.Track.Id, item.Track.Artist, item.Track.Title));
            else included.Add((item.Track, path));
        }
        if (included.Count == 0)
            throw new RuleViolation("export_no_file_locations",
                "None of this set's tracks has a file location. Import your library from Rekordbox to export playlists.");

        var suffix = " v" + version.ToString(CultureInfo.InvariantCulture);
        var (extension, mediaType, content) = format switch
        {
            SetExportFormat.M3u8 => ("m3u8", "audio/x-mpegurl", M3u8(included)),
            SetExportFormat.Rekordbox => ("xml", "application/xml", Rekordbox(name + suffix, included)),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        return new(setId, version, format, SafeFileName(name) + suffix + "." + extension,
            mediaType, content, included.Count, skipped);
    }

    public static string? DecodeLocation(string? location)
    {
        // Parse the two supported URI forms as strings so Windows and Unix servers agree.
        // Uri.LocalPath and filesystem path APIs apply host-OS rules and must not be used.
        if (location is null || !location.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = location[7..];
        var slash = rest.IndexOf('/');
        if (slash < 0 || (slash != 0 && !rest[..slash].Equals("localhost", StringComparison.OrdinalIgnoreCase))) return null;
        var path = rest[slash..];
        var end = path.IndexOfAny(['?', '#']);
        if (end >= 0) path = path[..end];
        // Backslashes are not URI separators. Reject malformed escapes and control characters,
        // including encoded line breaks which could inject extra M3U entries.
        if (path.Contains('\\')) return null;
        for (var i = 0; i < path.Length; i++)
            if (path[i] == '%' && (i + 2 >= path.Length || !Uri.IsHexDigit(path[i + 1]) || !Uri.IsHexDigit(path[i + 2])))
                return null;
        path = Uri.UnescapeDataString(path);
        if (path.Any(char.IsControl)) return null;
        if (path.Length >= 4 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] == '/')
            return path[1..].Replace('/', '\\');
        return path;
    }

    public static string SafeFileName(string name)
    {
        var replaced = new string(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray());
        var safe = string.Join(' ', replaced.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (safe.Length > 100)
        {
            var length = char.IsHighSurrogate(safe[99]) ? 99 : 100;
            safe = safe[..length].TrimEnd();
        }
        return safe.Length == 0 ? "MixPilot set" : safe;
    }

    private static string M3u8(IReadOnlyList<(TrackSnapshot Track, string Path)> tracks)
    {
        var text = new StringBuilder("#EXTM3U\n");
        foreach (var (track, path) in tracks)
            text.Append("#EXTINF:").Append(track.DurationSeconds.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(SingleLine(track.Artist)).Append(" - ").Append(SingleLine(track.Title)).Append('\n')
                .Append(path).Append('\n');
        return text.ToString();
    }

    private static string SingleLine(string text) => text.Replace("\r", "").Replace("\n", "");

    private static string Rekordbox(string playlistName, IReadOnlyList<(TrackSnapshot Track, string Path)> tracks)
    {
        using var stream = new MemoryStream();
        using (var xml = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false), Indent = true, NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Entitize
        }))
        {
            xml.WriteStartDocument();
            xml.WriteStartElement("DJ_PLAYLISTS");
            xml.WriteAttributeString("Version", "1.0.0");
            xml.WriteStartElement("PRODUCT");
            xml.WriteAttributeString("Name", "MixPilot");
            xml.WriteAttributeString("Version", "1.0");
            xml.WriteAttributeString("Company", "MixPilot");
            xml.WriteEndElement();
            xml.WriteStartElement("COLLECTION");
            xml.WriteAttributeString("Entries", tracks.Count.ToString(CultureInfo.InvariantCulture));
            for (var i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i].Track;
                xml.WriteStartElement("TRACK");
                xml.WriteAttributeString("TrackID", (i + 1).ToString(CultureInfo.InvariantCulture));
                xml.WriteAttributeString("Name", track.Title);
                xml.WriteAttributeString("Artist", track.Artist);
                if (!string.IsNullOrEmpty(track.Version)) xml.WriteAttributeString("Mix", track.Version);
                xml.WriteAttributeString("Genre", track.Genre);
                xml.WriteAttributeString("TotalTime", track.DurationSeconds.ToString(CultureInfo.InvariantCulture));
                if (track.Bpm is { } bpm) xml.WriteAttributeString("AverageBpm", bpm.ToString("0.00", CultureInfo.InvariantCulture));
                xml.WriteAttributeString("Location", track.SourceUrl);
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteStartElement("PLAYLISTS");
            xml.WriteStartElement("NODE");
            xml.WriteAttributeString("Type", "0");
            xml.WriteAttributeString("Name", "ROOT");
            xml.WriteAttributeString("Count", "1");
            xml.WriteStartElement("NODE");
            xml.WriteAttributeString("Name", playlistName);
            xml.WriteAttributeString("Type", "1");
            xml.WriteAttributeString("KeyType", "0");
            xml.WriteAttributeString("Entries", tracks.Count.ToString(CultureInfo.InvariantCulture));
            for (var i = 0; i < tracks.Count; i++)
            {
                xml.WriteStartElement("TRACK");
                xml.WriteAttributeString("Key", (i + 1).ToString(CultureInfo.InvariantCulture));
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteEndDocument();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
