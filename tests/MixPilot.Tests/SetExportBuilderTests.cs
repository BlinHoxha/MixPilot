using System.Globalization;
using System.Xml.Linq;
using MixPilot.Application.Services;
using MixPilot.Contracts;
using MixPilot.Domain;

namespace MixPilot.Tests;

public sealed class SetExportBuilderTests
{
    private static TrackSnapshot Track(int id, string? location) => new(new Guid(id, 0, 0, new byte[8]),
        "DJ & <Friends>", "Sunrise \"Live\"", "Extended", 301, 124.5m, "8A", 6, "House & Disco", "",
        false, SourceKind.MyLibrary, location, new() { CanReference = true });

    private static SetPlan Plan(params PlannedTrack[] tracks) => new(
        new(900, 110, 140, null, null, null, EnergyCurve.GradualBuild, SetMode.Planning, "HU", []), tracks, []);

    [Theory]
    [InlineData("file://localhost/C:/Music/Paper%20Sunrise.wav", @"C:\Music\Paper Sunrise.wav")]
    [InlineData("file:///C:/Music/Paper Sunrise.wav", @"C:\Music\Paper Sunrise.wav")]
    [InlineData("FILE://LOCALHOST/d:/M%C3%BAsica/%23mix%25%20%2B.wav", @"d:\Música\#mix% +.wav")]
    [InlineData("file:///C:/Music/a%2520b.wav", @"C:\Music\a%20b.wav")]
    [InlineData("file://localhost/Users/dj/Music/a%20b.mp3", "/Users/dj/Music/a b.mp3")]
    [InlineData("file:///home/dj/Música/%23mix.wav", "/home/dj/Música/#mix.wav")]
    [InlineData("file:///Users/dj/C%3A/song.mp3", "/Users/dj/C:/song.mp3")]
    [InlineData("file:///home/dj/song.mp3?query=ignored#fragment", "/home/dj/song.mp3")]
    public void Locations_decode_without_host_OS_path_rules(string location, string expected) =>
        Assert.Equal(expected, SetExportBuilder.DecodeLocation(location));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://localhost/C:/Music/a.mp3")]
    [InlineData("file://server/Music/a.mp3")]
    [InlineData("file://localhost.evil/C:/Music/a.mp3")]
    [InlineData("file://user@localhost/C:/Music/a.mp3")]
    [InlineData("file://localhost:80/C:/Music/a.mp3")]
    [InlineData("file://localhost")]
    [InlineData("file:relative.mp3")]
    [InlineData("Music/a.mp3")]
    [InlineData(@"C:\Music\a.mp3")]
    [InlineData(@"file:///C:\Music\a.mp3")]
    [InlineData("file:///Music/a%0Ab.mp3")]
    [InlineData("file:///Music/a%0Db.mp3")]
    [InlineData("file:///Music/a%00b.mp3")]
    [InlineData("file:///Music/a\nb.mp3")]
    [InlineData("file:///Music/a%.mp3")]
    [InlineData("file:///Music/a%ZZ.mp3")]
    public void Nonlocal_relative_and_unsafe_locations_are_skipped(string? location) =>
        Assert.Null(SetExportBuilder.DecodeLocation(location));

    [Theory]
    [InlineData("  My   set　 tonight  ", "My set tonight")]
    [InlineData("<>:\"/\\|?*\0\r\n", "____________")]
    [InlineData("", "MixPilot set")]
    [InlineData("   ", "MixPilot set")]
    [InlineData("Été & Friends", "Été & Friends")]
    public void File_names_are_safe_on_both_platforms(string name, string expected) =>
        Assert.Equal(expected, SetExportBuilder.SafeFileName(name));

    [Fact]
    public void File_names_limit_only_the_base_and_preserve_unicode_characters()
    {
        Assert.Equal(new string('a', 100), SetExportBuilder.SafeFileName(new string('a', 150)));
        Assert.Equal(new string('a', 99), SetExportBuilder.SafeFileName(new string('a', 99) + "🎵"));
        var result = SetExportBuilder.Build(Guid.NewGuid(), new string('a', 150), 12,
            Plan(new PlannedTrack(1, Track(1, "file:///a.mp3"), false, 1, [])), SetExportFormat.M3u8);
        Assert.Equal(new string('a', 100) + " v12.m3u8", result.FileName);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void M3u8_is_exact_LF_text_in_position_order_with_line_breaks_removed(string culture)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var first = Track(1, "file://localhost/C:/Music/Paper%20Sunrise.wav") with
            { Artist = "DJ\r\nOne", Title = "Été\nLive" };
            var second = Track(2, "file:///Users/dj/Music/%23mix.wav");
            var skipped = Track(3, "https://example.test/track");
            var id = Guid.NewGuid();
            var result = SetExportBuilder.Build(id, "Evening / set", 7, Plan(
                new(3, second, true, 1, []), new(2, skipped, false, 1, []), new(1, first, false, 1, [])), SetExportFormat.M3u8);
            Assert.Equal(id, result.SetId);
            Assert.Equal(7, result.Version);
            Assert.Equal(SetExportFormat.M3u8, result.Format);
            Assert.Equal("Evening _ set v7.m3u8", result.FileName);
            Assert.Equal("audio/x-mpegurl", result.MediaType);
            Assert.Equal("#EXTM3U\n#EXTINF:301,DJOne - ÉtéLive\nC:\\Music\\Paper Sunrise.wav\n" +
                "#EXTINF:301,DJ & <Friends> - Sunrise \"Live\"\n/Users/dj/Music/#mix.wav\n", result.Content);
            Assert.Equal(2, result.IncludedCount);
            Assert.Equal(new SetExportSkippedTrack(2, skipped.Id, skipped.Artist, skipped.Title), Assert.Single(result.SkippedTracks));
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void Rekordbox_has_matching_collection_and_playlist_ids_and_roundtrips_metadata(string culture)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var first = Track(1, "file://localhost/C:/Music/%C3%89t%C3%A9%20%26%20%23.wav");
            var second = Track(2, "file:///Users/dj/Music/a.mp3") with { Version = "", Bpm = null };
            var result = SetExportBuilder.Build(Guid.NewGuid(), "DJ's <Été> & \"Friends\"", 3, Plan(
                new(4, second, false, 1, []), new(2, Track(3, null), false, 1, []), new(1, first, false, 1, [])), SetExportFormat.Rekordbox);
            Assert.Equal("application/xml", result.MediaType);
            Assert.EndsWith(" v3.xml", result.FileName);
            Assert.Equal(SetExportFormat.Rekordbox, result.Format);
            Assert.Equal(2, result.IncludedCount);
            Assert.Equal(2, Assert.Single(result.SkippedTracks).Position);
            Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", result.Content);
            Assert.DoesNotContain('\r', result.Content);
            var document = XDocument.Parse(result.Content);
            var root = document.Root!;
            Assert.Equal("DJ_PLAYLISTS", root.Name.LocalName);
            Assert.Equal("1.0.0", (string?)root.Attribute("Version"));
            var product = root.Element("PRODUCT")!;
            Assert.Equal("MixPilot", (string?)product.Attribute("Name"));
            Assert.Equal("1.0", (string?)product.Attribute("Version"));
            Assert.Equal("MixPilot", (string?)product.Attribute("Company"));
            var collection = root.Element("COLLECTION")!;
            Assert.Equal("2", (string?)collection.Attribute("Entries"));
            var tracks = collection.Elements("TRACK").ToArray();
            Assert.Equal(new[] { "1", "2" }, tracks.Select(t => (string?)t.Attribute("TrackID")));
            Assert.Equal(first.Title, (string?)tracks[0].Attribute("Name"));
            Assert.Equal(first.Artist, (string?)tracks[0].Attribute("Artist"));
            Assert.Equal(first.Version, (string?)tracks[0].Attribute("Mix"));
            Assert.Equal(first.Genre, (string?)tracks[0].Attribute("Genre"));
            Assert.Equal("301", (string?)tracks[0].Attribute("TotalTime"));
            Assert.Equal("124.50", (string?)tracks[0].Attribute("AverageBpm"));
            Assert.Equal(first.SourceUrl, (string?)tracks[0].Attribute("Location"));
            Assert.Equal(second.SourceUrl, (string?)tracks[1].Attribute("Location"));
            Assert.Null(tracks[1].Attribute("AverageBpm"));
            Assert.Null(tracks[1].Attribute("Mix"));
            Assert.All(tracks, track => Assert.Null(track.Attribute("Tonality")));
            var node = root.Element("PLAYLISTS")!.Element("NODE")!;
            Assert.Equal("ROOT", (string?)node.Attribute("Name"));
            Assert.Equal("0", (string?)node.Attribute("Type"));
            Assert.Equal("1", (string?)node.Attribute("Count"));
            var playlist = Assert.Single(node.Elements("NODE"));
            Assert.Equal("DJ's <Été> & \"Friends\" v3", (string?)playlist.Attribute("Name"));
            Assert.Equal("1", (string?)playlist.Attribute("Type"));
            Assert.Equal("0", (string?)playlist.Attribute("KeyType"));
            Assert.Equal("2", (string?)playlist.Attribute("Entries"));
            Assert.Equal(new[] { "1", "2" }, playlist.Elements("TRACK").Select(t => (string?)t.Attribute("Key")));
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    [Theory]
    [InlineData(SetExportFormat.M3u8)]
    [InlineData(SetExportFormat.Rekordbox)]
    public void All_skipped_and_empty_sets_fail_with_a_domain_problem(SetExportFormat format)
    {
        foreach (var plan in new[] { Plan(), Plan(new PlannedTrack(1, Track(1, "https://example.test/a"), false, 1, [])) })
        {
            var error = Assert.Throws<RuleViolation>(() => SetExportBuilder.Build(Guid.NewGuid(), "Set", 1, plan, format));
            Assert.Equal("export_no_file_locations", error.Code);
            Assert.Equal(422, error.StatusCode);
            Assert.Equal("None of this set's tracks has a file location. Import your library from Rekordbox to export playlists.", error.Message);
        }
    }
}
