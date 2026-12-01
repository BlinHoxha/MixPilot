using System.Text;
using System.Xml.Linq;
using MixPilot.Application;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class RekordboxTrackReaderTests
{
    public static IEnumerable<object[]> ClassicKeys()
    {
        string[] minor = ["Abm/G#m", "Ebm/D#m", "Bbm/A#m", "Fm", "Cm", "Gm", "Dm", "Am", "Em", "Bm", "F#m/Gbm", "Dbm/C#m"];
        string[] major = ["B", "F#/Gb", "Db/C#", "Ab/G#", "Eb/D#", "Bb/A#", "F", "C", "G", "D", "A", "E"];
        for (int i = 0; i < 12; i++)
        {
            foreach (var key in minor[i].Split('/'))
            foreach (var suffix in new[] { "m", "min", "minor" })
                yield return [key[..^1] + suffix, $"{i + 1}A"];
            foreach (var key in major[i].Split('/')) yield return [key, $"{i + 1}B"];
        }
    }

    [Theory, MemberData(nameof(ClassicKeys))]
    public void Complete_classic_table_and_minor_suffixes(string value, string expected) =>
        Assert.Equal(expected, RekordboxTrackReader.ParseKey(" " + value + " "));

    [Fact]
    public void All_Open_Key_values_and_Camelot_values_use_the_expected_wheel()
    {
        int[] camelot = [8, 9, 10, 11, 12, 1, 2, 3, 4, 5, 6, 7];
        for (int n = 1; n <= 12; n++)
        {
            Assert.Equal($"{camelot[n - 1]}A", RekordboxTrackReader.ParseKey($"{n}m"));
            Assert.Equal($"{camelot[n - 1]}B", RekordboxTrackReader.ParseKey($"{n}D"));
            Assert.Equal($"{n}A", RekordboxTrackReader.ParseKey($"{n}a"));
            Assert.Equal($"{n}B", RekordboxTrackReader.ParseKey($"{n}b"));
        }
        foreach (var value in new string?[] { null, "", "unknown", "0m", "13d", "01A", "C major", "7x" })
            Assert.Null(RekordboxTrackReader.ParseKey(value));
    }

    [Theory]
    [InlineData("Energy 6", 6)]
    [InlineData("8A - Energy 10", 10)]
    [InlineData("energy:3", 3)]
    [InlineData("ENERGY - 9", 9)]
    [InlineData("Energy1", 1)]
    [InlineData("Energy 11", null)]
    [InlineData("Energy 0", null)]
    [InlineData("Energy 100", null)]
    [InlineData("highenergy 5", null)]
    [InlineData("Rating 9", null)]
    [InlineData(null, null)]
    public void Energy_uses_only_the_Mixed_In_Key_convention(string? comments, int? expected) =>
        Assert.Equal(expected, RekordboxTrackReader.ParseEnergy(comments));

    private static XElement Track(params (string Name, string Value)[] values)
    {
        var track = new XElement("TRACK", new XAttribute("Name", "Title"), new XAttribute("Artist", "Artist"), new XAttribute("TotalTime", "300"));
        foreach (var (name, value) in values) track.SetAttributeValue(name, value);
        return track;
    }

    private static async Task<RekordboxCollection> Read(string xml)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return await RekordboxTrackReader.Read(stream);
    }

    private static Task<RekordboxCollection> ReadTracks(params XElement[] tracks) =>
        Read(new XElement("DJ_PLAYLISTS", new XElement("COLLECTION", tracks)).ToString());

    [Theory]
    [InlineData("20", "20")]
    [InlineData("300", "300")]
    [InlineData("128.75", "128.75")]
    [InlineData("19.99", null)]
    [InlineData("300.01", null)]
    [InlineData("NaN", null)]
    [InlineData("128,5", null)]
    [InlineData("", null)]
    public async Task Bpm_is_invariant_bounded_and_optional(string value, string? expected)
    {
        var row = Assert.Single((await ReadTracks(Track(("AverageBpm", value)))).Tracks);
        Assert.Equal(expected is null ? (decimal?)null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), row.Metadata.Bpm);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("7200", true)]
    [InlineData("0", false)]
    [InlineData("7201", false)]
    [InlineData("-1", false)]
    [InlineData("3.5", false)]
    [InlineData("9999999999999", false)]
    [InlineData("", false)]
    public async Task Duration_must_be_an_integer_in_range(string value, bool valid)
    {
        var result = await ReadTracks(Track(("TotalTime", value)));
        Assert.Equal(valid ? 1 : 0, result.Tracks.Count);
        Assert.Equal(valid ? 0 : 1, result.SkippedInvalidCount);
    }

    [Theory]
    [InlineData("Name", 300)]
    [InlineData("Artist", 200)]
    [InlineData("Mix", 200)]
    [InlineData("Genre", 100)]
    [InlineData("Album", 200)]
    [InlineData("Label", 200)]
    public async Task Text_limits_match_track_writes(string name, int limit)
    {
        Assert.Single((await ReadTracks(Track((name, " " + new string('a', limit) + " ")))).Tracks);
        var invalid = await ReadTracks(Track((name, new string('a', limit + 1))));
        Assert.Empty(invalid.Tracks); Assert.Equal(1, invalid.SkippedInvalidCount);
    }

    [Fact]
    public async Task Required_fields_are_skipped_and_locations_are_metadata_only()
    {
        foreach (var name in new[] { "Name", "Artist", "TotalTime" })
        {
            var track = Track(); track.Attribute(name)!.Remove();
            Assert.Equal(1, (await ReadTracks(track)).SkippedInvalidCount);
            Assert.Equal(1, (await ReadTracks(Track((name, "  ")))).SkippedInvalidCount);
        }
        const string location = "file://localhost/C:/Music/nonexistent%20track.wav";
        var row = Assert.Single((await ReadTracks(Track(("Location", " " + location + " "), ("Year", "2020"),
            ("Name", " Title "), ("Artist", " Artist "), ("Mix", " Mix "), ("Genre", " House "),
            ("Album", " Album "), ("Label", " Label "), ("Tonality", " Am "), ("Comments", "Energy 6")))).Tracks);
        Assert.Equal(location, row.SourceUrl);
        Assert.Equal("Title", row.Metadata.Title); Assert.Equal("Artist", row.Metadata.Artist);
        Assert.Equal("Mix", row.Metadata.Version); Assert.Equal("House", row.Metadata.Genre);
        Assert.Equal("Album", row.Metadata.Album); Assert.Equal("Label", row.Metadata.Label);
        Assert.Equal("8A", row.Metadata.MusicalKey); Assert.Equal(6, row.Metadata.Energy);
        Assert.Null(row.Metadata.ReleaseDate); Assert.Null(row.Metadata.Tags);
        Assert.Null(row.Metadata.Subgenre); Assert.Equal("", row.Metadata.Mood); Assert.Null(row.Metadata.HasVocals);
        Assert.NotNull(Assert.Single((await ReadTracks(Track(("Location", new string('a', 2048))))).Tracks).SourceUrl);
        Assert.Null(Assert.Single((await ReadTracks(Track(("Location", new string('a', 2049))))).Tracks).SourceUrl);
    }

    [Fact]
    public async Task Only_direct_collection_tracks_are_read_and_children_are_skipped()
    {
        var track = Track(); track.Add(new XElement("TEMPO", Track()), new XElement("POSITION_MARK"));
        var document = new XElement("DJ_PLAYLISTS", new XElement("PRODUCT"), new XElement("COLLECTION", track, Track(("Name", "Second"))),
            new XElement("PLAYLISTS", Track(), new XElement("COLLECTION", Track())));
        var result = await Read(document.ToString());
        Assert.Equal(2, result.Tracks.Count); Assert.Equal(0, result.SkippedInvalidCount);
        Assert.Empty((await Read("<DJ_PLAYLISTS><COLLECTION /></DJ_PLAYLISTS>")).Tracks);
    }

    [Theory]
    [InlineData("<!DOCTYPE DJ_PLAYLISTS [<!ENTITY x SYSTEM 'file:///does-not-exist'>]><DJ_PLAYLISTS><COLLECTION /></DJ_PLAYLISTS>")]
    [InlineData("<!DOCTYPE DJ_PLAYLISTS [<!ENTITY x 'private-marker'>]><DJ_PLAYLISTS><COLLECTION><TRACK Name='&x;' /></COLLECTION></DJ_PLAYLISTS>")]
    [InlineData("<DJ_PLAYLISTS><COLLECTION><TRACK Name='private-marker'></COLLECTION></DJ_PLAYLISTS>")]
    [InlineData("<DJ_PLAYLISTS><COLLECTION /></DJ_PLAYLISTS><trailing />")]
    [InlineData("<OTHER><COLLECTION /></OTHER>")]
    [InlineData("<DJ_PLAYLISTS><PLAYLISTS><COLLECTION /></PLAYLISTS></DJ_PLAYLISTS>")]
    [InlineData("<DJ_PLAYLISTS><COLLECTION/><COLLECTION/></DJ_PLAYLISTS>")]
    [InlineData("")]
    public async Task Invalid_XML_and_entities_fail_without_echoing_input(string xml)
    {
        var error = await Assert.ThrowsAsync<RuleViolation>(() => Read(xml));
        Assert.Equal("rekordbox_invalid", error.Code); Assert.Equal(400, error.StatusCode);
        Assert.DoesNotContain("private-marker", error.Message); Assert.DoesNotContain("file:", error.Message);
    }

    [Fact]
    public async Task Track_limit_counts_invalid_rows_too_and_accepts_exactly_5000()
    {
        string xml = "<DJ_PLAYLISTS><COLLECTION>" + string.Concat(Enumerable.Repeat("<TRACK />", 5000));
        Assert.Equal(5000, (await Read(xml + "</COLLECTION></DJ_PLAYLISTS>")).SkippedInvalidCount);
        var error = await Assert.ThrowsAsync<RuleViolation>(() => Read(xml + "<TRACK /></COLLECTION></DJ_PLAYLISTS>"));
        Assert.Equal("rekordbox_invalid", error.Code);
    }
}
