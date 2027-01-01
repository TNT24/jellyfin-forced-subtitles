using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.ForcedSubtitles.OpenSubtitles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>What subtitles a video already has.</summary>
/// <param name="HasForced">A forced subtitle in the target language exists (embedded or external).</param>
/// <param name="HasFull">A regular subtitle in the target language exists.</param>
/// <param name="AudioLanguage">The default audio track's language, if known.</param>
/// <param name="AudioIsTarget">The default audio is in the target language (or unknown).</param>
/// <param name="IsAnalyzed">Jellyfin has probed the file (it has at least one audio track).</param>
public sealed record SubtitleState(bool HasForced, bool HasFull, string? AudioLanguage, bool AudioIsTarget, bool IsAnalyzed);

/// <summary>
/// Inspects a video's streams and builds OpenSubtitles queries for it.
/// </summary>
public sealed class SubtitleInspector
{
    private readonly ILocalizationManager _localization;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILibraryManager _libraryManager;

    // The names a language goes by never change, so each is looked up once (it searches every known culture).
    private readonly ConcurrentDictionary<string, HashSet<string>> _aliases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="SubtitleInspector"/> class.
    /// </summary>
    /// <param name="localization">Localization manager.</param>
    /// <param name="mediaSourceManager">Media source manager.</param>
    /// <param name="libraryManager">Library manager.</param>
    public SubtitleInspector(ILocalizationManager localization, IMediaSourceManager mediaSourceManager, ILibraryManager libraryManager)
    {
        _localization = localization;
        _mediaSourceManager = mediaSourceManager;
        _libraryManager = libraryManager;
    }

    /// <summary>Works out which subtitles a video already has in <paramref name="language"/>.</summary>
    /// <param name="video">The video.</param>
    /// <param name="language">Target language (any form Jellyfin understands, e.g. "eng").</param>
    /// <param name="ignorePaths">Subtitle files that were just deleted, which Jellyfin may still list.</param>
    /// <returns>The current subtitle state.</returns>
    public SubtitleState Inspect(Video video, string language, IReadOnlyCollection<string>? ignorePaths = null)
    {
        var aliases = _aliases.GetOrAdd(language, GetAliases);
        var streams = _mediaSourceManager.GetMediaStreams(video.Id);

        bool hasForced = false, hasFull = false;
        foreach (var s in streams.Where(s => s.Type == MediaStreamType.Subtitle))
        {
            if (!Matches(s.Language, aliases)
                || (s.Path is not null && ignorePaths?.Contains(s.Path, StringComparer.OrdinalIgnoreCase) == true))
            {
                continue;
            }

            if (IsForced(s))
            {
                hasForced = true;
            }
            else
            {
                hasFull = true;
            }
        }

        var audio = streams.Where(s => s.Type == MediaStreamType.Audio)
            .OrderByDescending(s => s.IsDefault)
            .ThenBy(s => s.Index)
            .FirstOrDefault();
        var audioLang = audio?.Language;
        var audioUnknown = string.IsNullOrWhiteSpace(audioLang)
            || audioLang.Equals("und", StringComparison.OrdinalIgnoreCase)
            || audioLang.Equals("unknown", StringComparison.OrdinalIgnoreCase);

        return new SubtitleState(hasForced, hasFull, audioLang, audioUnknown || Matches(audioLang, aliases), audio is not null);
    }

    /// <summary>
    /// Finds the movie or episode a video belongs to. That is the video itself, except for the extra versions of
    /// a film (e.g. "Film - Extended.mkv"), which Jellyfin keeps as separate items without ids of their own.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <returns>The main version, or the video itself.</returns>
    public Video GetMainVersion(Video video)
    {
        // PrimaryVersionId is text in Jellyfin 10.11 and a Guid in 12.
        foreach (var candidate in new[] { Convert.ToString(video.PrimaryVersionId, CultureInfo.InvariantCulture), video.OwnerId.ToString() })
        {
            if (Guid.TryParse(candidate, out var id) && !id.Equals(Guid.Empty) && !id.Equals(video.Id)
                && _libraryManager.GetItemById(id) is Video main and (Episode or MediaBrowser.Controller.Entities.Movies.Movie))
            {
                return main;
            }
        }

        return video;
    }

    /// <summary>Adds the other versions of each video (e.g. an extended cut kept in the same folder).</summary>
    /// <param name="videos">Videos.</param>
    /// <returns>The videos and their other versions, each once.</returns>
    public List<Video> WithOtherVersions(IReadOnlyList<Video> videos)
    {
#if !JELLYFIN_10_11
        // Asked once for all videos, as each video's versions are a database query in Jellyfin 12.
        var haveVersions = _libraryManager.GetItemIdsWithAlternateVersions(videos.Select(v => v.Id).ToList());
#endif
        var all = new List<Video>(videos.Count);
        foreach (var video in videos)
        {
            all.Add(video);
#if JELLYFIN_10_11
            all.AddRange(video.GetLocalAlternateVersionIds().Select(id => _libraryManager.GetItemById(id)).OfType<Video>());
            all.AddRange(video.GetLinkedAlternateVersions());
#else
            if (haveVersions.Contains(video.Id))
            {
                all.AddRange(_libraryManager.GetLocalAlternateVersionIds(video).Select(id => _libraryManager.GetItemById(id)).OfType<Video>());
                all.AddRange(_libraryManager.GetLinkedAlternateVersions(video));
            }
#endif
        }

        return all
            .Where(v => v.VideoType == VideoType.VideoFile && !string.IsNullOrEmpty(v.Path))
            .DistinctBy(v => v.Id)
            .ToList();
    }

    /// <summary>Gathers what subtitles are compared with.</summary>
    /// <param name="video">The video.</param>
    /// <returns>Its file name, title, year and frame rate.</returns>
    public VideoDetails GetDetails(Video video)
    {
        var main = GetMainVersion(video);
        var streams = _mediaSourceManager.GetMediaStreams(video.Id);
        var stream = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        IReadOnlyList<string?> titles = main is Episode episode
            ? [episode.SeriesName, episode.Name]
            : [main.Name, main.OriginalTitle];
        return new VideoDetails(video.Path, titles, main.ProductionYear, stream?.ReferenceFrameRate, GuessSource(streams));
    }

    /// <summary>Lists the subtitle files a video has in a language.</summary>
    /// <param name="video">The video.</param>
    /// <param name="language">The language.</param>
    /// <returns>Paths of .srt files.</returns>
    public List<string> GetSubtitleFiles(Video video, string language)
    {
        var aliases = _aliases.GetOrAdd(language, GetAliases);
        return _mediaSourceManager.GetMediaStreams(video.Id)
            .Where(s => s.Type == MediaStreamType.Subtitle && s.IsExternal && Matches(s.Language, aliases))
            .Select(s => s.Path)
            .Where(p => p is not null && p.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>Describes the subtitle tracks inside a video, for the results list.</summary>
    /// <param name="itemId">The video's id.</param>
    /// <returns>For example "English (text), 2 x unknown language (picture)", or null if there are none.</returns>
    public string? DescribeEmbedded(Guid itemId)
        => DescribeEmbedded(_mediaSourceManager.GetMediaStreams(itemId), code => _localization.FindLanguageInfo(code)?.DisplayName);

    /// <summary>Describes the subtitle tracks inside a video.</summary>
    /// <param name="streams">The video's tracks.</param>
    /// <param name="getName">Looks up a language's name.</param>
    /// <returns>The description, or null if there are none.</returns>
    internal static string? DescribeEmbedded(IEnumerable<MediaStream> streams, Func<string, string?> getName)
    {
        var tracks = streams
            .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal)
            .OrderBy(s => s.Index)
            .Select(s => (string.IsNullOrWhiteSpace(s.Language) || s.Language.Equals("und", StringComparison.OrdinalIgnoreCase) ? "unknown language" : getName(s.Language) ?? s.Language)
                + (IsForced(s) ? " forced" : string.Empty)
                + (s.IsTextSubtitleStream ? " (text)" : " (picture)"))
            .GroupBy(d => d)
            .Select(g => g.Count() > 1 ? $"{g.Count()} x {g.Key}" : g.Key)
            .ToList();
        return tracks.Count == 0 ? null : string.Join(", ", tracks);
    }

    /// <summary>Lists the tracks inside a video that subtitle timing can be compared with, best first.</summary>
    /// <param name="video">The video.</param>
    /// <param name="language">The wanted language.</param>
    /// <returns>Full text and PGS tracks.</returns>
    public List<MediaStream> GetTimingTracks(Video video, string language)
    {
        var aliases = _aliases.GetOrAdd(language, GetAliases);
        return _mediaSourceManager.GetMediaStreams(video.Id)
            .Where(s => s.Type == MediaStreamType.Subtitle && !s.IsExternal && (s.IsTextSubtitleStream || s.IsPgsSubtitleStream)
                && !IsForced(s) && s.Title?.Contains("comment", StringComparison.OrdinalIgnoreCase) != true)
            .OrderByDescending(s => Matches(s.Language, aliases))
            .ThenByDescending(s => s.IsTextSubtitleStream)
            .ThenBy(s => s.Index)
            .ToList();
    }

    /// <summary>
    /// Lists the separate subtitle files that are why a video counts as covered: forced ones when the audio is in
    /// the target language, full ones when it isn't. Subtitles inside the video can't be removed, so aren't listed.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <param name="language">The language.</param>
    /// <returns>Paths of text subtitle files that exist.</returns>
    public List<string> GetReplaceableFiles(Video video, string language)
    {
        var wantForced = Inspect(video, language).AudioIsTarget;
        return PickReplaceable(_mediaSourceManager.GetMediaStreams(video.Id), _aliases.GetOrAdd(language, GetAliases), wantForced)
            .Where(File.Exists)
            .ToList();
    }

    /// <summary>Picks the files for <see cref="GetReplaceableFiles"/>.</summary>
    /// <param name="streams">The video's tracks.</param>
    /// <param name="aliases">Names of the language.</param>
    /// <param name="forced">Whether forced or full subtitles are wanted.</param>
    /// <returns>Paths.</returns>
    internal static IEnumerable<string> PickReplaceable(IEnumerable<MediaStream> streams, HashSet<string> aliases, bool forced)
        => streams
            .Where(s => s.Type == MediaStreamType.Subtitle && s.IsExternal && Matches(s.Language, aliases) && IsForced(s) == forced)
            .Select(s => s.Path)
            .Where(p => Path.GetExtension(p)?.ToLowerInvariant() is ".srt" or ".ass" or ".ssa" or ".vtt")
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Works out a video's source from its tracks. Resolution alone doesn't tell: 1080p can be BluRay, streaming or TV.
    /// </summary>
    /// <param name="streams">The video's tracks.</param>
    /// <returns>The likely source.</returns>
    internal static TrackSource GuessSource(IReadOnlyList<MediaStream> streams)
    {
        var own = streams.Where(s => !s.IsExternal).ToList();
        var height = own.FirstOrDefault(s => s.Type == MediaStreamType.Video)?.Height ?? 0;
        static bool Has(string? text, string part) => text?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;

        // Widescreen films are cropped, so 720p can be as little as 520 lines high; the disc formats decide.
        if (own.Any(s => (s.Type == MediaStreamType.Subtitle && Has(s.Codec, "pgs"))
            || (s.Type == MediaStreamType.Audio && (Has(s.Codec, "truehd") || (Has(s.Codec, "dts") && Has(s.Profile, "HD"))))))
        {
            return TrackSource.BluRay;
        }

        if (height is > 0 and <= 576 && own.Any(s => s.Type == MediaStreamType.Subtitle && (Has(s.Codec, "dvdsub") || Has(s.Codec, "dvd_sub"))))
        {
            return TrackSource.Dvd;
        }

        return own.Any(s => s.Type == MediaStreamType.Audio && (Has(s.Codec, "eac3") || Has(s.Codec, "e-ac-3")))
            ? TrackSource.ProbablyWeb
            : TrackSource.Unknown;
    }

    /// <summary>Builds an OpenSubtitles search for a video.</summary>
    /// <param name="video">Movie or episode.</param>
    /// <param name="language">Target language.</param>
    /// <param name="foreignParts">Forced filter.</param>
    /// <returns>The query, or null if the video type is unsupported.</returns>
    public SubtitleQuery? BuildQuery(Video video, string language, ForeignPartsFilter foreignParts)
    {
        var query = new SubtitleQuery
        {
            Language = ToOpenSubtitlesLanguage(language),
            ForeignParts = foreignParts,
            MovieHash = MovieHash.TryCompute(video.Path),
            Year = GetMainVersion(video).ProductionYear,
        };

        switch (GetMainVersion(video))
        {
            case Episode episode:
                query.IsEpisode = true;
                query.SeasonNumber = episode.ParentIndexNumber;
                query.EpisodeNumber = episode.IndexNumber;
                var series = episode.Series;
                if (series is not null)
                {
                    query.ParentImdbId = ParseImdb(series.GetProviderId(MetadataProvider.Imdb));
                    query.ParentTmdbId = ParseInt(series.GetProviderId(MetadataProvider.Tmdb));
                    query.Text = series.Name;
                }

                // Prefer series id + season/episode: episode IMDb ids from metadata are often missing or
                // actually the series id, which would return every episode of the show.
                if (query.ParentImdbId is null && query.ParentTmdbId is null)
                {
                    query.ImdbId = ParseImdb(episode.GetProviderId(MetadataProvider.Imdb));
                }

                if (query.ImdbId is null && (query.SeasonNumber is null || query.EpisodeNumber is null))
                {
                    return null;
                }

                break;
            case MediaBrowser.Controller.Entities.Movies.Movie movie:
                query.ImdbId = ParseImdb(movie.GetProviderId(MetadataProvider.Imdb));
                query.TmdbId = ParseInt(movie.GetProviderId(MetadataProvider.Tmdb));
                query.Text = movie.Name;
                break;
            default:
                return null;
        }

        return query;
    }

    /// <summary>Finds the library video at a path.</summary>
    /// <param name="path">Media path.</param>
    /// <returns>The video, or null.</returns>
    public Video? FindVideo(string? path)
        => string.IsNullOrEmpty(path) ? null : _libraryManager.FindByPath(path, false) as Video;

    /// <summary>Converts a Jellyfin language to an OpenSubtitles language code.</summary>
    /// <param name="language">Language in any form.</param>
    /// <returns>OpenSubtitles code such as "en" or "pt-br".</returns>
    public string ToOpenSubtitlesLanguage(string language)
    {
        var l = language.Trim().ToLowerInvariant();
        switch (l)
        {
            case "pob" or "pt-br" or "ptbr":
                return "pt-br";
            case "por" or "pt":
                return "pt-pt";
            case "zho" or "chi" or "zh" or "zh-cn":
                return "zh-cn";
            case "zh-tw":
                return "zh-tw";
        }

        var info = _localization.FindLanguageInfo(l);
        return string.IsNullOrEmpty(info?.TwoLetterISOLanguageName) ? l : info.TwoLetterISOLanguageName.ToLowerInvariant();
    }

    /// <summary>Converts a language to Jellyfin's three-letter form.</summary>
    /// <param name="language">Language in any form.</param>
    /// <returns>ISO 639-2 code.</returns>
    public string ToThreeLetter(string language)
    {
        var l = language.Trim().ToLowerInvariant();
        if (l is "pt-br")
        {
            return "pob";
        }

        var info = _localization.FindLanguageInfo(l.Split('-')[0]);
        return string.IsNullOrEmpty(info?.ThreeLetterISOLanguageName) ? l : info.ThreeLetterISOLanguageName;
    }

    private static bool IsForced(MediaStream s)
    {
        if (s.IsForced)
        {
            return true;
        }

        // Many releases don't set the forced flag but name the track or file accordingly.
        static bool Hints(string? text) => !string.IsNullOrEmpty(text)
            && (text.Contains("forced", StringComparison.OrdinalIgnoreCase)
                || text.Contains("foreign", StringComparison.OrdinalIgnoreCase));

        return Hints(s.Title)
            || (s.IsExternal && Hints(Path.GetFileName(s.Path)));
    }

    private static bool Matches(string? language, HashSet<string> aliases)
        => !string.IsNullOrWhiteSpace(language) && aliases.Contains(language.Trim());

    private static int? ParseImdb(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return ParseInt(id.Trim().TrimStart('t', 'T'));
    }

    private static int? ParseInt(string? s)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    private HashSet<string> GetAliases(string language)
    {
        var names = new List<string?> { language };
        var info = _localization.FindLanguageInfo(language);
        if (info is not null)
        {
            names.AddRange([info.TwoLetterISOLanguageName, info.ThreeLetterISOLanguageName, info.DisplayName, info.Name]);
            names.AddRange(info.ThreeLetterISOLanguageNames ?? []);
        }

        return names.Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
