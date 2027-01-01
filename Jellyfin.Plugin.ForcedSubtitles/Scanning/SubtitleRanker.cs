using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.ForcedSubtitles.Configuration;
using Jellyfin.Plugin.ForcedSubtitles.OpenSubtitles;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>A chosen subtitle and the file to download.</summary>
/// <param name="Entry">The subtitle.</param>
/// <param name="File">Its file.</param>
/// <param name="Reason">Why it should fit the video, for the log (e.g. "same source, same frame rate").</param>
/// <param name="NeedsTimingCheck">Too little is known: only use it if its timing proves right.</param>
public sealed record RankedSubtitle(SubtitleEntry Entry, SubtitleFile File, string Reason, bool NeedsTimingCheck = false);

/// <summary>What is known about a video, to compare subtitles with.</summary>
/// <param name="Path">Path of the video, for its release name.</param>
/// <param name="Titles">The film's title, or the show's and episode's.</param>
/// <param name="Year">The year, if known.</param>
/// <param name="FrameRate">Frames per second, if known.</param>
/// <param name="TrackSource">Where the video's tracks suggest it came from, used when its name doesn't say.</param>
public sealed record VideoDetails(string? Path, IReadOnlyList<string?> Titles, int? Year, float? FrameRate, TrackSource TrackSource = TrackSource.Unknown);

/// <summary>What a video's audio and subtitle formats say about its source.</summary>
public enum TrackSource
{
    /// <summary>Nothing.</summary>
    Unknown,

    /// <summary>A BluRay: it has formats that are only used on discs.</summary>
    BluRay,

    /// <summary>A DVD: standard definition with DVD picture subtitles.</summary>
    Dvd,

    /// <summary>Probably a streaming service. Some BluRay encodes use the same audio format.</summary>
    ProbablyWeb
}

/// <summary>Subtitles the user said don't fit a video.</summary>
/// <param name="FileIds">OpenSubtitles file ids.</param>
/// <param name="Releases">Release names, for downloads from before file ids were remembered.</param>
public sealed record RejectedSubtitles(IReadOnlyCollection<int> FileIds, IReadOnlyCollection<string> Releases)
{
    /// <summary>Gets an empty list.</summary>
    public static RejectedSubtitles None { get; } = new([], []);

    /// <summary>Whether a subtitle was rejected.</summary>
    /// <param name="a">The subtitle.</param>
    /// <returns>True if it was.</returns>
    public bool Contains(SubtitleAttributes a)
        => a.Files.Any(f => FileIds.Contains(f.FileId))
            || (a.Release is not null && Releases.Contains(a.Release, StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Picks the subtitle most likely to sync with the user's file.
/// </summary>
public static class SubtitleRanker
{
    /// <summary>The reason given for a subtitle made for the exact file.</summary>
    public const string ExactMatch = "hash match";

    private enum Fit
    {
        Unknown,
        Same,
        Likely,
        Doubtful,
        Conflict
    }

    /// <summary>Picks the best candidate, or null if none is acceptable.</summary>
    /// <param name="results">Search results.</param>
    /// <param name="language">OpenSubtitles language code that was searched.</param>
    /// <param name="forced">Whether a forced subtitle is wanted.</param>
    /// <param name="video">The video.</param>
    /// <param name="config">Plugin settings.</param>
    /// <param name="requireHash">Only accept exact file-hash matches regardless of settings.</param>
    /// <param name="rejected">Subtitles the user said don't fit.</param>
    /// <returns>The best subtitle or null.</returns>
    public static RankedSubtitle? PickBest(IEnumerable<SubtitleEntry> results, string language, bool forced, VideoDetails video, PluginConfiguration config, bool requireHash = false, RejectedSubtitles? rejected = null)
        => Rank(results, language, forced, video, config, requireHash, rejected).FirstOrDefault();

    /// <summary>Lists the acceptable candidates, best first.</summary>
    /// <param name="results">Search results.</param>
    /// <param name="language">OpenSubtitles language code that was searched.</param>
    /// <param name="forced">Whether a forced subtitle is wanted.</param>
    /// <param name="video">The video.</param>
    /// <param name="config">Plugin settings.</param>
    /// <param name="requireHash">Only accept exact file-hash matches regardless of settings.</param>
    /// <param name="rejected">Subtitles the user said don't fit.</param>
    /// <param name="canCheckTiming">Also list doubtful ones, marked <see cref="RankedSubtitle.NeedsTimingCheck"/>.</param>
    /// <returns>The acceptable subtitles.</returns>
    public static IReadOnlyList<RankedSubtitle> Rank(IEnumerable<SubtitleEntry> results, string language, bool forced, VideoDetails video, PluginConfiguration config, bool requireHash = false, RejectedSubtitles? rejected = null, bool canCheckTiming = false)
    {
        var file = ParseVideo(video);

        return results
            .Where(r => string.Equals(r.Attributes.Language, language, StringComparison.OrdinalIgnoreCase))
            // Strict: the forced flag must match what we asked for, so we never save a full subtitle as forced.
            .Where(r => r.Attributes.ForeignPartsOnly == forced)
            .Where(r => !config.SkipMachineTranslated || (!r.Attributes.AiTranslated && !r.Attributes.MachineTranslated))
            .Where(r => !(config.RequireHashMatch || requireHash) || r.Attributes.MovieHashMatch == true)
            // Multi-CD subtitles don't map onto a single video file.
            .Where(r => r.Attributes.Files.Count == 1)
            .Where(r => rejected?.Contains(r.Attributes) != true)
            .Select(r => (Entry: r, Match: Compare(r.Attributes, file, video)))
            .Select(x => (x.Entry, x.Match, IsSure: x.Match.IsAcceptable(config.MatchStrictness)))
            .Where(x => x.IsSure || (canCheckTiming && config.MatchStrictness == MatchStrictness.Balanced && x.Match.IsPossible))
            .OrderByDescending(x => x.IsSure)
            .ThenByDescending(x => x.Match.Score(x.Entry.Attributes))
            .Select(x => new RankedSubtitle(x.Entry, x.Entry.Attributes.Files[0], x.Match.Describe(), !x.IsSure))
            .ToList();
    }

    /// <summary>Sorts results best first without dropping any, for a person to choose from.</summary>
    /// <param name="results">Search results.</param>
    /// <param name="video">The video.</param>
    /// <returns>All the results.</returns>
    public static IReadOnlyList<SubtitleEntry> Sort(IEnumerable<SubtitleEntry> results, VideoDetails video)
    {
        var file = ParseVideo(video);
        return results.OrderByDescending(r => Compare(r.Attributes, file, video).Score(r.Attributes)).ToList();
    }

    /// <summary>Says what is wrong with a subtitle that was downloaded earlier.</summary>
    /// <param name="a">The subtitle.</param>
    /// <param name="video">The video.</param>
    /// <returns>Why it probably doesn't fit (null if nothing contradicts it), and how it compares overall.</returns>
    public static (string? Problem, string Reason) Check(SubtitleAttributes a, VideoDetails video)
    {
        var match = Compare(a, ParseVideo(video), video);
        return (match.HasConflict && !match.Hash ? match.Describe() : null, match.Describe());
    }

    private static ReleaseInfo ParseVideo(VideoDetails video)
    {
        var file = ReleaseInfo.Parse(Path.GetFileNameWithoutExtension(video.Path), video.Titles, video.Year);
        if (file.Sources.Count > 0)
        {
            return file;
        }

        // Renamed files often keep the release name on their folder. A folder without a year or season isn't
        // about this title (e.g. "BluRay films").
        var folder = ReleaseInfo.Parse(Path.GetFileName(Path.GetDirectoryName(video.Path)), video.Titles, video.Year);
        return folder.IsRelease ? file.With(folder) : file;
    }

    private static Match Compare(SubtitleAttributes a, ReleaseInfo file, VideoDetails video)
    {
        var name = string.IsNullOrWhiteSpace(a.Release) ? Path.GetFileNameWithoutExtension(a.Files.FirstOrDefault()?.FileName) : a.Release;
        var sub = ReleaseInfo.Parse(name, video.Titles, video.Year);

        var source = file.Sources.Count == 0 ? CompareTracks(video.TrackSource, sub)
            : sub.Sources.Count == 0 ? Fit.Unknown
            : file.Sources.Overlaps(sub.Sources) ? Fit.Same : Fit.Conflict;

        // Recorded in a cinema: never the timing of a proper release, whatever the video is.
        if (sub.Sources.Count > 0 && sub.Sources.All(s => s == "Cinema") && !file.Sources.Contains("Cinema"))
        {
            source = Fit.Conflict;
        }

        // Shared words out of all words, so a name that says almost nothing doesn't count as a perfect match.
        var total = file.Tags.Count + sub.Tags.Count;
        var overlap = total == 0 ? 0 : 2.0 * file.Tags.Count(sub.Tags.Contains) / total;

        return new Match(
            a.MovieHashMatch == true,
            source,
            CompareEditions(file, sub),
            CompareFrameRates(video.FrameRate, a.Fps),
            file.Group is not null && file.Group == sub.Group,
            overlap);
    }

    private static Fit CompareTracks(TrackSource tracks, ReleaseInfo sub)
    {
        if (tracks == TrackSource.Unknown || sub.Sources.Count == 0)
        {
            return Fit.Unknown;
        }

        // Not certain enough to turn a subtitle down.
        if (tracks == TrackSource.ProbablyWeb)
        {
            return sub.Sources.Contains("WEB") ? Fit.Likely : Fit.Doubtful;
        }

        return sub.Sources.Contains(tracks == TrackSource.Dvd ? "DVD" : "BluRay") ? Fit.Same : Fit.Conflict;
    }

    private static Fit CompareEditions(ReleaseInfo file, ReleaseInfo sub)
    {
        if (file.Editions.Overlaps(sub.Editions))
        {
            return Fit.Same;
        }

        if (file.Editions.Count > 0 && sub.Editions.Count > 0)
        {
            return Fit.Conflict;
        }

        var named = file.Editions.Count > 0 ? file : sub;
        var other = ReferenceEquals(named, file) ? sub : file;
        if (named.Editions.All(e => e == ReleaseInfo.Theatrical))
        {
            return Fit.Unknown;
        }

        // A full release name that mentions no special cut is the normal one. A bare "Film (2001)" says nothing.
        return other.Sources.Count > 0 ? Fit.Conflict : Fit.Doubtful;
    }

    /// <summary>
    /// Films are sped up from 24 to 25 fps for PAL, which shifts every line by 4%. The other common rates
    /// (23.976, 24, 29.97, 59.94...) repeat frames instead and play at the same speed, so they don't conflict.
    /// </summary>
    private static Fit CompareFrameRates(float? video, float? subtitle)
    {
        if (IsPal(video) is not bool videoIsPal || IsPal(subtitle) is not bool subtitleIsPal)
        {
            return Fit.Unknown;
        }

        if (videoIsPal != subtitleIsPal)
        {
            return Fit.Conflict;
        }

        return IsNear(video!.Value, subtitle!.Value, 0.0005f) ? Fit.Same : Fit.Unknown;
    }

    // Null when the rate is missing or unusual.
    private static bool? IsPal(float? fps)
    {
        if (fps is not float f)
        {
            return null;
        }

        if (IsNear(f, 25, 0.005f) || IsNear(f, 50, 0.005f))
        {
            return true;
        }

        return IsNear(f, 24, 0.005f) || IsNear(f, 30, 0.005f) || IsNear(f, 48, 0.005f) || IsNear(f, 60, 0.005f) ? false : null;
    }

    private static bool IsNear(float a, float b, float tolerance) => Math.Abs(a - b) <= b * tolerance;

    private readonly record struct Match(bool Hash, Fit Source, Fit Edition, Fit FrameRate, bool SameGroup, double Overlap)
    {
        public bool HasConflict => Source == Fit.Conflict || Edition == Fit.Conflict || FrameRate == Fit.Conflict;

        // Nearly every film is 23.976 fps, so that alone says little.
        public bool IsPossible => !HasConflict && FrameRate == Fit.Same;

        public bool IsAcceptable(MatchStrictness strictness)
        {
            if (Hash || strictness == MatchStrictness.Loose)
            {
                return true;
            }

            if (HasConflict)
            {
                return false;
            }

            var sameRelease = Source == Fit.Same || SameGroup;
            return strictness == MatchStrictness.Strict
                ? sameRelease && Edition != Fit.Doubtful
                : sameRelease || Source == Fit.Likely;
        }

        public double Score(SubtitleAttributes a)
        {
            double score = Hash ? 2000 : 0;
            score += Points(Source, 100);
            score += Points(Edition, 60);
            score += Points(FrameRate, 60);
            score += SameGroup ? 150 : 0;
            score += 60 * Overlap;
            score += a.FromTrusted == true ? 50 : 0;
            score += a.HearingImpaired ? 0 : 20;
            score += 10 * Math.Log10(1 + Math.Max(0, a.DownloadCount));
            score += a.Ratings ?? 0;
            return score;
        }

        public string Describe()
        {
            if (Hash)
            {
                return ExactMatch;
            }

            var parts = new List<string>();
            void Add(Fit fit, string what)
            {
                if (fit is Fit.Same or Fit.Conflict)
                {
                    parts.Add((fit == Fit.Same ? "same " : "different ") + what);
                }
            }

            if (SameGroup)
            {
                parts.Add("same release group");
            }

            Add(Source, "source");
            if (Source == Fit.Likely)
            {
                parts.Add("probably same source");
            }

            Add(Edition, "cut");
            Add(FrameRate, "frame rate");
            return parts.Count > 0 ? string.Join(", ", parts) : "unsure match";
        }

        private static double Points(Fit fit, double same) => fit switch
        {
            Fit.Same => same,
            Fit.Likely => same / 2,
            Fit.Doubtful => -60,
            Fit.Conflict => -400,
            _ => 0
        };
    }
}
