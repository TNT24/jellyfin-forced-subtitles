using System.IO;
using Jellyfin.Plugin.ForcedSubtitles.Configuration;
using Jellyfin.Plugin.ForcedSubtitles.Notifications;
using Jellyfin.Plugin.ForcedSubtitles.OpenSubtitles;
using Jellyfin.Plugin.ForcedSubtitles.Scanning;
using Xunit;

namespace Jellyfin.Plugin.ForcedSubtitles.Tests;

public class QueryStringTests
{
    [Fact]
    public void Movie_ParamsAreSortedAndLowercase()
    {
        var qs = OpenSubtitlesClient.BuildQueryString(new SubtitleQuery
        {
            Language = "EN",
            ImdbId = 113277,
            TmdbId = 949,
            Text = "Heat",
            MovieHash = "ABCDEF0123456789",
            ForeignParts = ForeignPartsFilter.Only
        });

        Assert.Equal("foreign_parts_only=only&imdb_id=113277&languages=en&moviehash=abcdef0123456789&type=movie", qs);
    }

    [Fact]
    public void Movie_WithoutIds_FallsBackToTitleAndYear()
    {
        var qs = OpenSubtitlesClient.BuildQueryString(new SubtitleQuery { Text = "Some Film", Year = 2001 });
        Assert.Equal("foreign_parts_only=include&languages=en&query=some%20film&type=movie&year=2001", qs);
    }

    [Fact]
    public void Episode_UsesParentIdWithSeasonAndEpisode()
    {
        var qs = OpenSubtitlesClient.BuildQueryString(new SubtitleQuery
        {
            IsEpisode = true,
            ParentImdbId = 903747,
            SeasonNumber = 2,
            EpisodeNumber = 5,
            ForeignParts = ForeignPartsFilter.Exclude
        });

        Assert.Equal("episode_number=5&foreign_parts_only=exclude&languages=en&parent_imdb_id=903747&season_number=2&type=episode", qs);
    }

    [Fact]
    public void StrongId_OnlyWhenAnIdIsPresent()
    {
        Assert.False(new SubtitleQuery { Text = "x" }.HasStrongId);
        Assert.True(new SubtitleQuery { ParentTmdbId = 1 }.HasStrongId);
    }
}

public class RankerTests
{
    private static SubtitleEntry Sub(int fileId, bool forced, string release = "x", bool hash = false, int downloads = 0, string lang = "en", bool machine = false, int files = 1, float? fps = null)
    {
        var a = new SubtitleAttributes
        {
            Language = lang,
            ForeignPartsOnly = forced,
            Release = release,
            MovieHashMatch = hash,
            DownloadCount = downloads,
            MachineTranslated = machine,
            Fps = fps
        };
        for (int i = 0; i < files; i++)
        {
            a.Files.Add(new SubtitleFile { FileId = fileId + i });
        }

        return new SubtitleEntry { Id = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture), Attributes = a };
    }

    private static readonly PluginConfiguration Config = new();

    private static VideoDetails Video(string path, float? fps = null, string title = "Heat", int? year = 1995) => new(path, [title], year, fps);

    private static int? Pick(string file, MatchStrictness strictness, float? fps, params SubtitleEntry[] subs)
        => SubtitleRanker.PickBest(subs, "en", true, Video("/m/" + file + ".mkv", fps), new PluginConfiguration { MatchStrictness = strictness })?.File.FileId;

    [Theory]
    [InlineData("Heat.1995.1080p.BluRay.x264-GRP", "Heat.1995.1080p.WEB-DL.x264-OTHER")] // source
    [InlineData("Heat (1995) Bluray-1080p", "Heat.1995.HDTV.x264-OTHER")]
    [InlineData("Heat.1995.1080p.BluRay.x264-GRP", "Heat.1995.EXTENDED.1080p.BluRay.x264-GRP")] // cut
    [InlineData("Heat (1995) {edition-Director's Cut} Bluray-1080p", "Heat.1995.1080p.BluRay.x264-GRP")]
    [InlineData("Heat (1995) - Extended", "Heat.1995.Theatrical.BluRay")]
    public void Conflicts_AreOnlyAcceptedWhenLoose(string file, string release)
    {
        var sub = Sub(1, true, release, downloads: 90000, fps: 23.976f);
        Assert.Null(Pick(file, MatchStrictness.Balanced, 23.976f, sub));
        Assert.Null(Pick(file, MatchStrictness.Strict, 23.976f, sub));
        Assert.Equal(1, Pick(file, MatchStrictness.Loose, 23.976f, sub));
        // An exact file match beats what the names say.
        sub.Attributes.MovieHashMatch = true;
        Assert.Equal(1, Pick(file, MatchStrictness.Strict, 23.976f, sub));
    }

    [Theory]
    [InlineData("Heat (1995) WEBDL-1080p", "Heat.1995.1080p.WEB-DL.DD5.1-X")]
    [InlineData("Heat (1995) Bluray-1080p", "Heat 1995 Blu-Ray 720p")]
    [InlineData("Heat (1995) Bluray-1080p", "Heat.1995.BDRip.XviD-X")]
    [InlineData("Heat (1995) [tmdbid-949] - [WEBRip-1080p]", "Heat.1995.AMZN.WEB-DL")]
    [InlineData("Heat.1995.Extended.BluRay-X", "Heat (1995) Extended Cut Blu-ray")]
    [InlineData("Heat.1995.BluRay-X", "Heat.1995.Theatrical.Cut.BluRay-Y")]
    [InlineData("Heat.1995.BluRay-X", "Heat.1995.WEB-DL / Heat.1995.BluRay")]
    public void SameSourceSpeltDifferently_IsAccepted(string file, string release)
        => Assert.Equal(1, Pick(file, MatchStrictness.Strict, null, Sub(1, true, release)));

    [Theory]
    [InlineData(23.976f, 25f, false)]
    [InlineData(25f, 23.976f, false)]
    [InlineData(25f, 50f, true)]
    [InlineData(23.976f, 29.97f, true)] // NTSC repeats frames; it plays at the same speed
    [InlineData(23.976f, 24f, true)]
    [InlineData(23.976f, 0f, true)] // not given
    public void FrameRates_ConflictOnlyWhenSpeedDiffers(float video, float sub, bool accepted)
        => Assert.Equal(accepted ? 1 : null, Pick("Heat.1995.BluRay-X", MatchStrictness.Balanced, video, Sub(1, true, "Heat.1995.BluRay-Y", fps: sub)));

    [Fact]
    public void PlainFileName_SameFrameRateOnlyCountsWithATimingCheck()
    {
        Assert.Null(Pick("Heat (1995)", MatchStrictness.Balanced, 23.976f, Sub(1, true, "Heat.1995.BluRay-Y")));
        Assert.Null(Pick("Heat (1995)", MatchStrictness.Balanced, 23.976f, Sub(1, true, "Heat.1995.BluRay-Y", fps: 23.98f)));
        var listed = SubtitleRanker.Rank(
            [Sub(1, true, "Heat.1995.BluRay-Y", fps: 23.98f), Sub(2, true, "Heat.1995.1080p.TS-Y", fps: 23.98f), Sub(3, true, "Heat.1995.BluRay-Z")],
            "en", true, Video("/m/Heat (1995).mkv", 23.976f), Config, canCheckTiming: true);
        Assert.Equal([(1, true)], listed.Select(x => (x.File.FileId, x.NeedsTimingCheck)));
        Assert.Null(Pick("Heat (1995)", MatchStrictness.Strict, 23.976f, Sub(1, true, "Heat.1995.BluRay-Y", fps: 23.98f)));
    }

    [Fact]
    public void BareRelease_DoesNotBeatTheSameRelease()
        => Assert.Equal(2, Pick("Heat.1995.1080p.BluRay.x264-GRP", MatchStrictness.Loose, null,
            Sub(1, true, "Heat.1995", downloads: 90000), Sub(2, true, "Heat.1995.1080p.BluRay.x264-GRP")));

    [Fact]
    public void Titles_AreNotMistakenForTags()
    {
        var web = new VideoDetails("/m/Charlotte's Web (1973) Bluray-1080p.mkv", ["Charlotte's Web"], 1973, null);
        Assert.NotNull(SubtitleRanker.PickBest([Sub(1, true, "Charlottes.Web.1973.BluRay.x264-X")], "en", true, web, Config));
        var episode = new VideoDetails("/m/Show - S01E02 - The Extended Family WEBDL-1080p.mkv", ["Show", "The Extended Family"], 2010, null);
        Assert.NotNull(SubtitleRanker.PickBest([Sub(1, true, "Show.S01E02.720p.WEB-DL-X")], "en", true, episode, Config));
    }

    [Fact]
    public void RejectedSubtitles_AreNeverPickedAgain()
    {
        SubtitleEntry[] subs = [Sub(1, true, "Heat.1995.BluRay-A", hash: true), Sub(2, true, "Heat.1995.BluRay-B", downloads: 9), Sub(3, true, "Heat.1995.BluRay-C")];
        var best = SubtitleRanker.PickBest(subs, "en", true, Video("/m/Heat.1995.BluRay.mkv"), Config, rejected: new RejectedSubtitles([1], ["heat.1995.bluray-b"]));
        Assert.Equal(3, best!.File.FileId);
    }

    [Fact]
    public void Sort_KeepsEverything_LikeliestFirst()
    {
        var sorted = SubtitleRanker.Sort([Sub(1, false, "Heat.1995.WEB", downloads: 90000), Sub(2, true, "Heat.1995.BluRay")], Video("/m/Heat.1995.BluRay.mkv"));
        Assert.Equal(["2", "1"], sorted.Select(x => x.Id));
    }

    [Fact]
    public void NeverPicksFullSubtitleWhenForcedWanted()
    {
        var best = SubtitleRanker.PickBest([Sub(1, forced: false, downloads: 99999)], "en", forced: true, Video("/m/Heat.mkv"), Config);
        Assert.Null(best);
    }

    [Fact]
    public void PrefersHashMatch()
    {
        var best = SubtitleRanker.PickBest(
            [Sub(1, true, downloads: 50000), Sub(2, true, hash: true)],
            "en", true, Video("/m/Heat.mkv"), Config);
        Assert.Equal(2, best!.File.FileId);
    }

    [Fact]
    public void PrefersReleaseNameMatchingFile()
    {
        var best = SubtitleRanker.PickBest(
            [Sub(1, true, "Heat.1995.720p.WEB-DL", downloads: 3000), Sub(2, true, "Heat.1995.1080p.BluRay.x264-GROUP", downloads: 100)],
            "en", true, Video("/m/Heat.1995.1080p.BluRay.x264-GROUP.mkv"), Config);
        Assert.Equal(2, best!.File.FileId);
    }

    [Fact]
    public void FiltersLanguageMachineTranslationAndMultiCd()
    {
        var best = SubtitleRanker.PickBest(
            [Sub(1, true, lang: "fr"), Sub(2, true, machine: true), Sub(3, true, files: 2)],
            "en", true, Video("/m/a.mkv"), Config);
        Assert.Null(best);
    }

    [Fact]
    public void RequireHash_RejectsNonHashResults()
    {
        var best = SubtitleRanker.PickBest([Sub(1, true, downloads: 1000)], "en", true, Video("/m/a.mkv"), Config, requireHash: true);
        Assert.Null(best);
    }
}

public class UpgradeTests
{
    private static readonly System.DateTime Now = new(2026, 10, 11, 12, 0, 0, System.DateTimeKind.Utc);

    private static bool Due(double hoursAgo, bool recent = true, string? reason = "same source", bool enabled = true, ScanStatus status = ScanStatus.Downloaded, double? checkedHoursAgo = null)
        => ForcedSubtitleProcessor.ShouldUpgrade(
            new ScanRecord { Status = status, SavedPath = "a.srt", MatchReason = reason, LastChecked = Now.AddHours(-hoursAgo), UpgradeChecked = checkedHoursAgo is double h ? Now.AddHours(-h) : null },
            new PluginConfiguration { UpgradeRecent = enabled },
            Now,
            recent);

    [Fact]
    public void LooksDaily_ForRecentInexactDownloads()
    {
        Assert.True(Due(24));
        Assert.True(Due(24, reason: null));
        Assert.True(Due(100, checkedHoursAgo: 23.9));
        Assert.False(Due(2));
        Assert.False(Due(100, checkedHoursAgo: 2));
        Assert.False(Due(24, recent: false));
        Assert.False(Due(24, reason: SubtitleRanker.ExactMatch));
        Assert.False(Due(24, enabled: false));
        Assert.False(Due(24, status: ScanStatus.NotFound));
        Assert.False(ForcedSubtitleProcessor.ShouldUpgrade(null, new PluginConfiguration(), Now, true));
    }
}

public class ReportFilterTests
{
    [Theory]
    [InlineData(null, null, "Alien,Heat,Jaws")]
    [InlineData("", " HEA ", "Heat")]
    [InlineData("flagged", null, "Alien")]
    [InlineData("downloaded", null, "Heat")]
    [InlineData("NotFound", "alien", "")]
    [InlineData(null, "up", "Up")]
    [InlineData("AlreadyHas", null, "Alien,Up")]
    public void Filters(string? filter, string? term, string expected)
    {
        KeyValuePair<Guid, ScanRecord> R(string name, ScanStatus status, string? warning = null)
            => new(Guid.NewGuid(), new ScanRecord { Name = name, Status = status, Warning = warning });
        var all = new[] { R("Alien", ScanStatus.AlreadyHas, "too long"), R("Heat", ScanStatus.Downloaded), R("Jaws", ScanStatus.NotFound), R("Up", ScanStatus.AlreadyHas) };
        Assert.Equal(expected, string.Join(',', Jellyfin.Plugin.ForcedSubtitles.Api.ForcedSubtitlesController.Filter(all, filter, term).Select(x => x.Value.Name)));
    }
}

public class ReplaceableFileTests
{
    [Theory]
    [InlineData(true, "a.eng.forced.srt")]
    [InlineData(false, "a.eng.srt")]
    public void OnlySeparateFilesOfTheWantedKind(bool forced, string expected)
    {
        static MediaBrowser.Model.Entities.MediaStream S(string? path, string language = "eng", bool isForced = false)
            => new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle, Path = path, Language = language, IsForced = isForced, IsExternal = path is not null };
        var streams = new[] { S(null, isForced: true), S(null), S("a.eng.forced.srt", isForced: true), S("a.eng.srt"), S("a.fre.forced.srt", "fre", true), S("a.fre.srt", "fre"), S("a.eng.idx", isForced: forced) };
        Assert.Equal([expected], SubtitleInspector.PickReplaceable(streams, ["eng", "en"], forced));
    }
}

public class EmbeddedTrackTests
{
    [Fact]
    public void DescribesOnlyTracksInsideTheVideo()
    {
        static MediaBrowser.Model.Entities.MediaStream S(string codec, string? language, bool forced = false, bool external = false)
            => new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle, Codec = codec, Language = language, IsForced = forced, IsExternal = external };
        static string? Name(string code) => code == "eng" ? "English" : null;
        Assert.Equal(
            "English (text), English forced (text), 2 x unknown language (picture), xyz (picture)",
            SubtitleInspector.DescribeEmbedded([S("subrip", "eng", external: true), S("subrip", "eng"), S("subrip", "eng", true), S("PGSSUB", null), S("PGSSUB", "und"), S("PGSSUB", "xyz")], Name));
        Assert.Null(SubtitleInspector.DescribeEmbedded([S("subrip", "eng", external: true)], Name));
    }
}

public class TrackSourceTests
{
    private static MediaBrowser.Model.Entities.MediaStream Stream(MediaBrowser.Model.Entities.MediaStreamType type, string codec, string? profile = null, int? height = null, bool external = false)
        => new() { Type = type, Codec = codec, Profile = profile, Height = height, IsExternal = external };

    [Theory]
    [InlineData("truehd", null, "subrip", 1080, false, TrackSource.BluRay)]
    [InlineData("dts", "DTS-HD MA", "subrip", 800, false, TrackSource.BluRay)]
    [InlineData("eac3", null, "PGSSUB", 1080, false, TrackSource.BluRay)]
    [InlineData("eac3", null, "subrip", 1080, false, TrackSource.ProbablyWeb)]
    [InlineData("ac3", null, "DVDSUB", 576, false, TrackSource.Dvd)]
    [InlineData("ac3", null, "DVDSUB", 1080, false, TrackSource.Unknown)]
    [InlineData("aac", null, "PGSSUB", 1080, true, TrackSource.Unknown)]
    [InlineData("dts", "DTS", "subrip", 1080, false, TrackSource.Unknown)]
    public void Tracks_SuggestTheSource(string audio, string? profile, string subtitle, int height, bool external, TrackSource expected)
        => Assert.Equal(expected, SubtitleInspector.GuessSource([
            Stream(MediaBrowser.Model.Entities.MediaStreamType.Video, "h264", height: height),
            Stream(MediaBrowser.Model.Entities.MediaStreamType.Audio, audio, profile),
            Stream(MediaBrowser.Model.Entities.MediaStreamType.Subtitle, subtitle, external: external)]));

    private static bool Accepts(string path, TrackSource tracks, string release, MatchStrictness strictness = MatchStrictness.Balanced)
    {
        var a = new SubtitleAttributes { Language = "en", Release = release };
        a.Files.Add(new SubtitleFile { FileId = 1 });
        return SubtitleRanker.PickBest([new SubtitleEntry { Attributes = a }], "en", false, new VideoDetails(path, ["Heat"], 1995, null, tracks), new PluginConfiguration { MatchStrictness = strictness }) is not null;
    }

    [Fact]
    public void PlainFileName_FallsBackToTracks()
    {
        const string Plain = "/films/Heat (1995)/Heat (1995).mkv";
        Assert.True(Accepts(Plain, TrackSource.BluRay, "Heat.1995.BluRay-X", MatchStrictness.Strict));
        Assert.False(Accepts(Plain, TrackSource.BluRay, "Heat.1995.WEB-DL-X"));
        Assert.True(Accepts(Plain, TrackSource.ProbablyWeb, "Heat.1995.WEB-DL-X"));
        Assert.False(Accepts(Plain, TrackSource.ProbablyWeb, "Heat.1995.WEB-DL-X", MatchStrictness.Strict));

        // What the name says wins.
        Assert.True(Accepts("/films/Heat (1995) WEBDL-1080p.mkv", TrackSource.BluRay, "Heat.1995.WEB-DL-X"));
    }

    [Fact]
    public void PlainFileName_FallsBackToItsFolder()
    {
        Assert.True(Accepts("/films/Heat.1995.1080p.BluRay-GRP/heat.mkv", TrackSource.Unknown, "Heat.1995.BluRay-X"));
        Assert.False(Accepts("/films/Heat.1995.1080p.BluRay-GRP/heat.mkv", TrackSource.Unknown, "Heat.1995.WEB-DL-X"));
        Assert.False(Accepts("/BluRay films/heat.mkv", TrackSource.Unknown, "Heat.1995.BluRay-X"));
    }

    [Fact]
    public void Check_ReportsOnlyContradictions()
    {
        var video = new VideoDetails("/films/Heat (1995) Bluray-1080p.mkv", ["Heat"], 1995, 23.976f);
        Assert.Equal("different source", SubtitleRanker.Check(new SubtitleAttributes { Release = "Heat.1995.WEB-DL-X" }, video).Problem);
        Assert.Null(SubtitleRanker.Check(new SubtitleAttributes { Release = "Heat.1995" }, video).Problem);
        Assert.Null(SubtitleRanker.Check(new SubtitleAttributes { Release = "Heat.1995.WEB-DL-X", MovieHashMatch = true }, video).Problem);
        Assert.Null(SubtitleRanker.Check(new SubtitleAttributes(), video).Problem);
    }
}

public class SubtitleTimingTests
{
    private static bool RunsPastEnd(System.TimeSpan? runtime, params string[] starts)
        => SubtitleTiming.RunsPastEnd(System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n\r\n", starts.Select((t, i) => $"{i + 1}\r\n{t},000 --> {t},900\r\nHello"))), runtime);

    [Fact]
    public void LinesAfterTheEnd_DoNotFit()
    {
        var runtime = System.TimeSpan.FromMinutes(100);
        Assert.True(RunsPastEnd(runtime, "00:01:00", "01:41:00", "01:42:00"));
        Assert.False(RunsPastEnd(runtime, "00:01:00", "01:39:59", "01:40:03"));
        Assert.False(RunsPastEnd(runtime, "00:01:00", "99:59:59")); // a closing advert
        Assert.False(RunsPastEnd(null, "01:41:00", "01:42:00"));
    }

    [Fact]
    public void Fingerprint_DependsOnTimingOnly()
    {
        static string F(string text, System.Text.Encoding? encoding = null) => SubtitleTiming.Fingerprint((encoding ?? System.Text.Encoding.UTF8).GetBytes(text));
        var original = F("1\r\n00:00:01,000 --> 00:00:02,500\r\nCaf\u00e9\r\n");
        Assert.Equal(original, F("1\n00:00:01.000 --> 00:00:02.500\nCaf\u00e9\n", System.Text.Encoding.Latin1));
        Assert.NotEqual(original, F("1\r\n00:00:01,200 --> 00:00:02,700\r\nCaf\u00e9\r\n"));
        Assert.NotEqual(F("no cues"), F("none here"));
    }
}

public class TimingMatcherTests
{
    // Dialogue like a real film's: lines every few seconds, in clusters.
    private static double[] Track(int seed, int count = 1200)
    {
        var random = new Random(seed);
        var t = 30.0;
        return Enumerable.Range(0, count).Select(_ => t += 1.2 + (random.NextDouble() * 3) + (random.Next(12) == 0 ? 25 : 0)).ToArray();
    }

    // Some of the lines, each a little off as another person timed them.
    private static double[] Some(double[] track, int seed, int count, double noise = 0.15)
    {
        var random = new Random(seed);
        return track.OrderBy(_ => random.Next()).Take(count).Select(t => t + ((random.NextDouble() - 0.5) * 2 * noise)).Order().ToArray();
    }

    [Theory]
    [InlineData(20)]
    [InlineData(60)]
    [InlineData(900)]
    public void RecognisesGoodShiftedAndWrongSpeed(int lines)
    {
        for (int seed = 0; seed < 8; seed++)
        {
            var track = Track(seed);
            var sub = Some(track, seed + 100, lines);
            Assert.Equal(TimingVerdict.Good, TimingMatcher.Compare(sub, track).Verdict);

            var late = TimingMatcher.Compare(sub.Select(t => t + 7.3).ToArray(), track);
            Assert.Equal(TimingVerdict.Fixable, late.Verdict);
            Assert.Equal(1, late.Scale);
            Assert.InRange(late.Offset, -7.5, -7.1);

            var pal = TimingMatcher.Compare(sub.Select(t => (t * 23.976 / 25) + 2).ToArray(), track);
            Assert.Equal(TimingVerdict.Fixable, pal.Verdict);
            Assert.All(sub, t => Assert.InRange((((t * 23.976 / 25) + 2) * pal.Scale) + pal.Offset - t, -0.6, 0.6));
        }
    }

    [Theory]
    [InlineData(80)]
    [InlineData(100)]
    [InlineData(120)]
    public void DifferentCut_IsBad(int before)
    {
        for (int seed = 0; seed < 8; seed++)
        {
            var track = Track(seed);
            var sub = Some(track, seed + 2, 200);
            Assert.Equal(TimingVerdict.Bad, TimingMatcher.Compare(sub.Select((t, i) => i < before ? t : t + 45).ToArray(), track).Verdict);
        }
    }

    [Fact]
    public void LinesMissingFromTheTrack_DoNotMakeItBad()
    {
        // A full track may leave out the foreign lines, which are then timed right but match nothing.
        for (int seed = 0; seed < 8; seed++)
        {
            var track = Track(seed);
            var sub = Some(track, seed + 2, 200);
            var without = track.Where(t => !sub.Where((_, i) => i % 10 < 3).Any(s => Math.Abs(s - t) < 0.2)).ToArray();
            Assert.Equal(TimingVerdict.Good, TimingMatcher.Compare(sub, without).Verdict);
        }
    }

    [Fact]
    public void UnrelatedOrFewLines_ProveNothing()
    {
        System.Threading.Tasks.Parallel.For(0, 60, seed =>
        {
            foreach (var lines in new[] { 2, 4, 8, 15, 40, 300 })
            {
                Assert.Equal(TimingVerdict.Unknown, TimingMatcher.Compare(Some(Track(seed + 500), seed, lines), Track(seed)).Verdict);
            }
        });
    }

    [Fact]
    public void Retime_ChangesOnlyTheTimes()
    {
        var srt = System.Text.Encoding.Latin1.GetBytes("1\r\n00:00:01,000 --> 00:00:02,500\r\nCaf\u00e9 \u00ff\r\n\r\n2\r\n01:00:00,000 --> 01:00:01,000\r\nB\r\n");
        Assert.Equal(
            "1\r\n00:00:00,000 --> 00:00:01,000\r\nCaf\u00e9 \u00ff\r\n\r\n2\r\n00:59:58,500 --> 00:59:59,500\r\nB\r\n",
            System.Text.Encoding.Latin1.GetString(SubtitleTiming.Retime(srt, 1, -1.5)));
        Assert.Equal([1, 3600], SubtitleTiming.ReadStarts(srt));
    }

    [Fact]
    public void ReadPgs_FindsWhenPicturesAppear()
    {
        static byte[] Segment(double time, byte type, params byte[] data)
        {
            var b = new byte[13 + data.Length];
            b[0] = (byte)'P';
            b[1] = (byte)'G';
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(2), (uint)(time * 90000));
            b[10] = type;
            b[12] = (byte)data.Length;
            data.CopyTo(b, 13);
            return b;
        }

        static byte[] Screen(double time, byte state, byte objects) => Segment(time, 0x16, 0, 0, 0, 0, 0, 0, 0, state, 0, 0, objects);
        byte[] sup = [.. Screen(10, 0x80, 1), .. Segment(10, 0x15, 1, 2, 3), .. Screen(12, 0, 0), .. Screen(20, 0x80, 1), .. Screen(20.5, 0, 1), .. Screen(23, 0x80, 2), .. Screen(25, 0, 0), (byte)'P'];
        Assert.Equal([10, 20, 23], TimingMatcher.ReadPgs(sup));
    }
}

public class ScanStoreTests
{
    // Only answers PluginConfigurationsPath, the one path the store uses.
    public class PathsProxy : System.Reflection.DispatchProxy
    {
        public string Root { get; set; } = string.Empty;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => Root;
    }

    [Fact]
    public void Rejections_SurviveLaterResultsAndRestarts()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var paths = System.Reflection.DispatchProxy.Create<MediaBrowser.Common.Configuration.IApplicationPaths, PathsProxy>();
            ((PathsProxy)(object)paths).Root = root;
            ScanStore Open() => new(paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<ScanStore>.Instance);
            Guid a = Guid.NewGuid(), b = Guid.NewGuid();

            var store = Open();
            store.Reject(a, new ScanRecord { Status = ScanStatus.Downloaded, FileId = 7, SavedPath = "a.srt", Detail = "Forced: Rel-A" });
            store.Reject(b, new ScanRecord { Status = ScanStatus.Downloaded, SavedPath = "b.srt", Detail = "Forced: Rel: B" });
            Assert.Equal("a.srt", store.Get(a)!.RemovedPath);
            store.Set(a, new ScanRecord { Status = ScanStatus.Downloaded, FileId = 9, RejectedFileIds = [8] });
            store.Save();

            Assert.Equal([7, 8], Open().Get(a)!.RejectedFileIds);
            Assert.Empty(Open().Get(a)!.RejectedReleases);
            Assert.Equal(["Rel: B"], Open().Get(b)!.RejectedReleases);
            Assert.Equal(ScanStatus.Rejected, Open().Get(b)!.Status);

            var c = Guid.NewGuid();
            store.RejectExisting(c, "Film", ["c.srt"], ["T1"]);
            Assert.Equal(["c.srt"], store.Get(c)!.RemovedPaths);
            store.Set(c, new ScanRecord { Status = ScanStatus.NotFound });
            store.Save();
            Assert.Equal(["T1"], Open().Get(c)!.RejectedTimings);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

public class MovieHashTests
{
    [Fact]
    public void SmallOrMissingFile_ReturnsNull()
    {
        Assert.Null(MovieHash.TryCompute("/does/not/exist.mkv"));
        var tmp = Path.GetTempFileName();
        File.WriteAllBytes(tmp, new byte[1000]);
        Assert.Null(MovieHash.TryCompute(tmp));
        File.Delete(tmp);
    }

    [Fact]
    public void ZeroFile_HashIsFileSize()
    {
        // All-zero content contributes nothing, so the hash is just the length.
        var tmp = Path.GetTempFileName();
        File.WriteAllBytes(tmp, new byte[200_000]);
        Assert.Equal(200_000L.ToString("x16"), MovieHash.TryCompute(tmp));
        File.Delete(tmp);
    }

    [Fact]
    public void SumsFirstAndLastChunksLittleEndian()
    {
        var data = new byte[200_000];
        data[0] = 1;                    // +1 in first chunk
        data[200_000 - 8] = 2;          // +2 in last chunk (8-byte aligned from end)
        var tmp = Path.GetTempFileName();
        File.WriteAllBytes(tmp, data);
        Assert.Equal((200_000L + 3).ToString("x16"), MovieHash.TryCompute(tmp));
        File.Delete(tmp);
    }
}

public class RetryDelayTests
{
    private static readonly System.DateTimeOffset Now = new(2026, 10, 11, 12, 0, 0, System.TimeSpan.Zero);

    [Fact]
    public void NoHeader_UsesShortBackoff()
    {
        Assert.Equal(System.TimeSpan.FromSeconds(1), OpenSubtitlesClient.GetRetryDelay(null, 0, Now));
        Assert.Equal(System.TimeSpan.FromSeconds(3), OpenSubtitlesClient.GetRetryDelay(null, 2, Now));
    }

    [Fact]
    public void DeltaHeader_IsHonoured()
    {
        var header = new System.Net.Http.Headers.RetryConditionHeaderValue(System.TimeSpan.FromSeconds(7));
        Assert.Equal(System.TimeSpan.FromSeconds(7), OpenSubtitlesClient.GetRetryDelay(header, 0, Now));
    }

    [Fact]
    public void DateHeader_IsHonoured()
    {
        var header = new System.Net.Http.Headers.RetryConditionHeaderValue(Now.AddSeconds(5));
        Assert.Equal(System.TimeSpan.FromSeconds(5), OpenSubtitlesClient.GetRetryDelay(header, 0, Now));
    }

    [Fact]
    public void LongWait_IsCapped()
    {
        var header = new System.Net.Http.Headers.RetryConditionHeaderValue(System.TimeSpan.FromHours(1));
        Assert.Equal(System.TimeSpan.FromSeconds(30), OpenSubtitlesClient.GetRetryDelay(header, 0, Now));
    }

    [Fact]
    public void PastDate_FallsBackToBackoff()
    {
        var header = new System.Net.Http.Headers.RetryConditionHeaderValue(Now.AddSeconds(-5));
        Assert.Equal(System.TimeSpan.FromSeconds(2), OpenSubtitlesClient.GetRetryDelay(header, 1, Now));
    }
}

public class SearchAgainTests
{
    private static readonly System.DateTime Now = new(2026, 10, 11, 12, 0, 0, System.DateTimeKind.Utc);
    private static readonly PluginConfiguration Config = new() { RecheckAfterDays = 14 };

    private static bool Search(ScanStatus? status, double hoursAgo, string? detail = null, string? savedPath = null, bool fileExists = true, bool isRecent = false)
    {
        var record = status is null ? null : new ScanRecord
        {
            Status = status.Value,
            LastChecked = Now.AddHours(-hoursAgo),
            Detail = detail,
            SavedPath = savedPath
        };
        return ForcedSubtitleProcessor.ShouldSearch(record, Config, Now, _ => fileExists, isRecent);
    }

    [Fact]
    public void NeverChecked_Searches() => Assert.True(Search(null, 0));

    [Fact]
    public void HadSubtitleBefore_Searches() => Assert.True(Search(ScanStatus.AlreadyHas, 1));

    [Fact]
    public void Downloaded_FileStillThere_Waits() => Assert.False(Search(ScanStatus.Downloaded, 1, savedPath: "a.srt"));

    [Fact]
    public void Downloaded_FileDeleted_Searches() => Assert.True(Search(ScanStatus.Downloaded, 1, savedPath: "a.srt", fileExists: false));

    [Fact]
    public void Downloaded_OldRecordWithoutPath_Waits() => Assert.False(Search(ScanStatus.Downloaded, 1000));

    [Fact]
    public void NotFound_WaitsRecheckDays()
    {
        Assert.False(Search(ScanStatus.NotFound, 13 * 24));
        Assert.True(Search(ScanStatus.NotFound, 14 * 24));
    }

    [Fact]
    public void NotFound_RecentVideo_RetriesNextDay()
    {
        Assert.False(Search(ScanStatus.NotFound, 6, isRecent: true));
        Assert.True(Search(ScanStatus.NotFound, 24, isRecent: true));
    }

    // The daily run checks each video a little after the same time each day; a wait of exactly 24 hours (or 14 days)
    // would then miss by seconds and slip a whole day.
    [Fact]
    public void DailyRun_SlightlyUnderTheWait_StillSearches()
    {
        Assert.True(Search(ScanStatus.NotFound, (14 * 24) - 0.1));
        Assert.True(Search(ScanStatus.NotFound, 23.9, isRecent: true));
        Assert.True(Search(ScanStatus.Error, 23.9, "Access denied"));
    }

    [Fact]
    public void Error_WaitsAboutADay()
    {
        Assert.False(Search(ScanStatus.Error, 12, "Access denied"));
        Assert.True(Search(ScanStatus.Error, 24, "Access denied"));
    }

    [Fact]
    public void QuotaError_RetriesNextRun() => Assert.True(Search(ScanStatus.Error, 1, "Quota reached, will retry next run"));

    [Fact]
    public void Recent_WhenAddedOrAiredInLastTwoWeeks()
    {
        var old = Now.AddYears(-3);
        Assert.True(ForcedSubtitleProcessor.IsRecent(Now.AddDays(-2), null, Now));
        Assert.True(ForcedSubtitleProcessor.IsRecent(old, Now.AddDays(-3), Now));
        Assert.False(ForcedSubtitleProcessor.IsRecent(old, null, Now));
        Assert.False(ForcedSubtitleProcessor.IsRecent(Now.AddDays(-30), Now.AddDays(-40), Now));
    }
}

public class QuotaResetTests
{
    private static readonly System.DateTime Now = new(2026, 10, 11, 12, 0, 0, System.DateTimeKind.Utc);

    [Fact]
    public void UtcResetTime_IsUsed()
    {
        var reset = new System.DateTime(2026, 10, 11, 18, 30, 0, System.DateTimeKind.Utc);
        Assert.Equal(reset, OpenSubtitlesClient.GetDownloadsBlockedUntil(reset, Now));
    }

    [Fact]
    public void ResetTimeWithoutZone_IsTreatedAsUtc()
    {
        var reset = new System.DateTime(2026, 10, 11, 18, 30, 0, System.DateTimeKind.Unspecified);
        var until = OpenSubtitlesClient.GetDownloadsBlockedUntil(reset, Now);
        Assert.Equal(System.DateTimeKind.Utc, until.Kind);
        Assert.Equal(18, until.Hour);
    }

    [Fact]
    public void MissingOrPastResetTime_WaitsAnHour()
    {
        Assert.Equal(Now.AddHours(1), OpenSubtitlesClient.GetDownloadsBlockedUntil(null, Now));
        Assert.Equal(Now.AddHours(1), OpenSubtitlesClient.GetDownloadsBlockedUntil(Now.AddMinutes(-5), Now));
    }
}

public class DownloadLimitPersistenceTests
{
    private static readonly System.DateTime Now = new(2026, 10, 11, 12, 0, 0, System.DateTimeKind.Utc);

    [Fact]
    public void SavedTime_RoundTripsAsUtc()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "download-limit.txt");
        try
        {
            var until = new System.DateTime(2026, 10, 11, 18, 30, 0, System.DateTimeKind.Utc);
            OpenSubtitlesClient.WriteBlockedUntil(path, until);
            var read = OpenSubtitlesClient.ReadBlockedUntil(path);
            Assert.Equal(until, read);
            Assert.Equal(System.DateTimeKind.Utc, read!.Value.Kind);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void MissingOrGarbledFile_ReadsAsNotBlocked()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Assert.Null(OpenSubtitlesClient.ReadBlockedUntil(path));
        try
        {
            File.WriteAllText(path, "not a date");
            Assert.Null(OpenSubtitlesClient.ReadBlockedUntil(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResumeWait_IsFiveMinutesAfterReset()
    {
        Assert.Equal(System.TimeSpan.FromMinutes(65), DownloadLimitMonitor.GetResumeWait(Now.AddHours(1), Now));
    }

    [Fact]
    public void ResumeWait_IsZeroOnceRenewed_AndCappedWhenFarOff()
    {
        Assert.Equal(System.TimeSpan.Zero, DownloadLimitMonitor.GetResumeWait(Now.AddHours(-1), Now));
        Assert.Equal(System.TimeSpan.FromDays(2), DownloadLimitMonitor.GetResumeWait(Now.AddDays(30), Now));
    }
}

public class DiscordMessageTests
{
    private static DownloadedSubtitle Download(string name, bool forced = true, int? remaining = null)
        => new(Guid.NewGuid(), name, forced, "eng", false, remaining);

    [Fact]
    public void NothingDownloaded_NoMessage()
    {
        Assert.Null(DiscordMessageBuilder.BuildDownloads([], string.Empty));
    }

    [Fact]
    public void Downloads_CountsEachKind_AndShowsTheLastRemaining()
    {
        var msg = DiscordMessageBuilder.BuildDownloads([Download("A", remaining: 9), Download("B", remaining: 8), Download("C", forced: false)], string.Empty)!;
        Assert.Equal("💬 **Downloaded 2 forced subtitles and 1 full subtitle**", msg["content"]!.GetValue<string>());
        Assert.Equal("8 downloads left today", msg["embeds"]![0]!["footer"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void Downloads_LinkToTheVideo_WhenServerAddressIsSet()
    {
        var d = Download("Heat (1995)");
        var description = DiscordMessageBuilder.BuildDownloads([d], "https://jf.example.com/")!["embeds"]![0]!["description"]!.GetValue<string>();
        Assert.Contains($"(https://jf.example.com/web/#/details?id={d.ItemId:N})", description);
    }

    [Fact]
    public void LongRuns_AreCutShort()
    {
        var downloads = Enumerable.Range(0, 40).Select(i => Download("Film " + i)).ToList();
        var description = DiscordMessageBuilder.BuildDownloads(downloads, string.Empty)!["embeds"]![0]!["description"]!.GetValue<string>();
        Assert.EndsWith("…and 15 more", description);
    }

    [Fact]
    public void NeverPingsAnyone()
    {
        var msg = DiscordMessageBuilder.BuildDownloads([Download("@everyone")], string.Empty)!;
        Assert.Empty(msg["allowed_mentions"]!["parse"]!.AsArray());
    }

    [Fact]
    public void Timestamp_UsesDiscordFormat()
    {
        Assert.Equal("<t:0:R> (<t:0:f>)", DiscordMessageBuilder.Timestamp(DateTime.UnixEpoch));
    }

    [Fact]
    public void SameProblem_IsReportedOncePerDay()
    {
        var notifier = new SubtitleNotifier(null!, null!);
        var now = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(notifier.IsNewProblem("bad password", now));
        Assert.False(notifier.IsNewProblem("bad password", now.AddHours(5)));
        Assert.True(notifier.IsNewProblem("other", now.AddHours(6)));
        Assert.True(notifier.IsNewProblem("bad password", now.AddHours(7)));
        Assert.True(notifier.IsNewProblem("bad password", now.AddHours(32)));
    }
}

public class LoginHostTests
{
    [Theory]
    [InlineData("vip-api.opensubtitles.com", "vip-api.opensubtitles.com")]
    [InlineData("https://vip-api.opensubtitles.com/", "vip-api.opensubtitles.com")]
    [InlineData("  API.OpenSubtitles.com  ", "api.opensubtitles.com")]
    [InlineData("opensubtitles.com", "opensubtitles.com")]
    public void OpenSubtitlesHostsAreUsed(string baseUrl, string expected)
    {
        Assert.Equal(expected, OpenSubtitlesClient.ResolveHost(baseUrl));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("evil.example.com")]
    [InlineData("opensubtitles.com.evil.example")]
    [InlineData("evilopensubtitles.com")]
    [InlineData("http://api.opensubtitles.com")]
    [InlineData("https://api.opensubtitles.com:8443")]
    [InlineData("https://user@api.opensubtitles.com")]
    [InlineData("https://api.opensubtitles.com/elsewhere")]
    [InlineData("ftp://api.opensubtitles.com")]
    public void OtherHostsKeepTheDefault(string? baseUrl)
    {
        Assert.Equal("api.opensubtitles.com", OpenSubtitlesClient.ResolveHost(baseUrl));
    }
}

public class DiscordRetryAfterTests
{
    [Theory]
    [InlineData(0, 0.5)]
    [InlineData(-3, 0.5)]
    [InlineData(2.5, 2.5)]
    [InlineData(86400, 60)]
    [InlineData(1e300, 60)]
    [InlineData(double.NaN, 0.5)]
    public void WaitIsClamped(double seconds, double expected)
    {
        Assert.Equal(System.TimeSpan.FromSeconds(expected), DiscordNotifier.ClampRetryAfter(seconds));
    }
}
