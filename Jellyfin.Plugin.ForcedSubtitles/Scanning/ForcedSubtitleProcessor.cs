using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ForcedSubtitles.Configuration;
using Jellyfin.Plugin.ForcedSubtitles.Notifications;
using Jellyfin.Plugin.ForcedSubtitles.OpenSubtitles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>
/// Walks the selected libraries, works out which videos are missing subtitles,
/// and downloads only what is missing.
/// </summary>
public sealed class ForcedSubtitleProcessor
{
    // Failed videos wait this long before another try, so a permanent failure doesn't cost a search every run.
    private static readonly TimeSpan ErrorRetryAfter = TimeSpan.FromDays(1);

    // Subtitles for a new episode or film are often uploaded in the days after it comes out, so a recent
    // video where nothing was found is searched again daily for this long, instead of waiting RecheckAfterDays.
    private static readonly TimeSpan RecentWindow = TimeSpan.FromDays(14);
    private static readonly TimeSpan RecentRecheckAfter = TimeSpan.FromDays(1);

    // Waits are shortened by this much, so the daily 3am run picks up what the previous one checked a few
    // seconds or minutes after 3am, instead of each wait slipping by a whole extra day.
    private static readonly TimeSpan Slack = TimeSpan.FromHours(4);

    private readonly ILibraryManager _libraryManager;
    private readonly SubtitleSaver _saver;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly OpenSubtitlesClient _client;
    private readonly SubtitleInspector _inspector;
    private readonly ScanStore _store;
    private readonly ActivityLog _activity;
    private readonly SubtitleNotifier _notifier;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="ForcedSubtitleProcessor"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="saver">Subtitle saver.</param>
    /// <param name="providerManager">Provider manager.</param>
    /// <param name="fileSystem">File system.</param>
    /// <param name="client">OpenSubtitles client.</param>
    /// <param name="inspector">Subtitle inspector.</param>
    /// <param name="store">Scan state store.</param>
    /// <param name="activity">Activity log.</param>
    /// <param name="notifier">Discord notifications.</param>
    public ForcedSubtitleProcessor(
        ILibraryManager libraryManager,
        SubtitleSaver saver,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        OpenSubtitlesClient client,
        SubtitleInspector inspector,
        ScanStore store,
        ActivityLog activity,
        SubtitleNotifier notifier)
    {
        _libraryManager = libraryManager;
        _saver = saver;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _client = client;
        _inspector = inspector;
        _store = store;
        _activity = activity;
        _notifier = notifier;
    }

    private enum Need
    {
        Nothing,
        Forced,
        Full
    }

    /// <summary>Gets a value indicating whether a run is in progress.</summary>
    public bool IsRunning => _runLock.CurrentCount == 0;

    /// <summary>Checks videos and downloads missing subtitles.</summary>
    /// <param name="newItemsOnly">Only look at videos never checked before (used after library scans and imports).</param>
    /// <param name="progress">Progress reporter (0-100).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What happened.</returns>
    public Task<RunResult> RunAsync(bool newItemsOnly, IProgress<double> progress, CancellationToken cancellationToken)
        => RunCoreAsync(newItemsOnly, null, null, progress, cancellationToken);

    /// <summary>
    /// Searches again for the given videos straight away, ignoring when they were last searched.
    /// Waits for a check that is already running to finish first.
    /// </summary>
    /// <param name="label">What was picked, for the log (e.g. the show's name).</param>
    /// <param name="videos">The videos to search for.</param>
    public void ResearchInBackground(string label, IReadOnlyList<Video> videos)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await RunCoreAsync(false, videos, label, new Progress<double>(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _activity.Error("Re-search failed", ex);
            }
        });
    }

    private async Task<RunResult> RunCoreAsync(bool newItemsOnly, IReadOnlyList<Video>? only, string? label, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!_client.IsConfigured)
        {
            _activity.Warning("No OpenSubtitles API key configured; skipping run");
            return RunResult.NotRun;
        }

        // A scheduled run and a post-scan run shouldn't overlap and double-download. A re-search the user
        // asked for waits its turn instead of being dropped.
        if (only is not null)
        {
            if (!await _runLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                _activity.Info($"Re-search of {label} will start when the current check finishes");
                await _runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else if (!await _runLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            if (!newItemsOnly)
            {
                _activity.Info("A check is already running; skipping this one");
            }

            return RunResult.Busy;
        }

        try
        {
            // Searching is pointless while nothing can be downloaded; the next run picks up where this left off.
            if (_client.DownloadsBlockedUntil is DateTime blocked)
            {
                _activity.Info($"Daily download limit used up until {FormatUtc(blocked)}; skipping {(only is null ? "run" : "re-search of " + label)}");
                return RunResult.NotRun;
            }

            // Check the login once up front; otherwise bad credentials turn every video into an error.
            try
            {
                await _client.EnsureLoggedInAsync(false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _activity.Warning("Can't log in to OpenSubtitles; skipping run: " + ex.Message);
                await _notifier.LoginFailedAsync(ex.Message, cancellationToken).ConfigureAwait(false);
                return RunResult.NotRun;
            }

            var videos = only ?? GetVideos(config);
            if (!newItemsOnly && only is null)
            {
                // A run over every library and type has just listed every video Jellyfin has, so anything else
                // is gone. Otherwise (or if the list is empty, which is more likely a hiccup than an empty server) each
                // remembered video is looked up on its own.
                var removed = CoversEverything(config) && videos.Count > 0
                    ? _store.RemoveAllExcept(videos.Select(v => v.Id).ToHashSet())
                    : _store.RemoveWhereMissing(id => _libraryManager.GetItemById(id) is not null);
                if (removed > 0)
                {
                    _activity.Info($"Forgot {removed} videos that are no longer in Jellyfin");
                }
            }

            if (only is not null)
            {
                _activity.Info($"Searching again for {label} ({videos.Count} {(videos.Count == 1 ? "video" : "videos")})");
            }
            else if (!newItemsOnly)
            {
                _activity.Info($"Checking {videos.Count} videos");
            }

            int downloads = 0, searched = 0, notFound = 0, errors = 0;
            var downloaded = new List<DownloadedSubtitle>();
            var notAnalyzed = new HashSet<Guid>();
            for (int i = 0; i < videos.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report(100.0 * i / Math.Max(1, videos.Count));

                var video = videos[i];
                var record = _store.Get(video.Id);
                if (newItemsOnly && record is not null)
                {
                    continue;
                }

                // A re-search ignores the wait after "none available" or an error. A subtitle this plugin
                // downloaded that is still on disk is kept, though: Jellyfin may just not have picked it up yet.
                if (only is not null && record?.Status != ScanStatus.Downloaded)
                {
                    record = null;
                }

                var outcome = await ProcessAsync(video, record, config, downloaded, notAnalyzed, cancellationToken).ConfigureAwait(false);
                if (outcome is null)
                {
                    continue;
                }

                searched++;
                _store.Set(video.Id, outcome);
                switch (outcome.Status)
                {
                    case ScanStatus.Downloaded:
                        downloads++;
                        break;
                    case ScanStatus.NotFound:
                        notFound++;
                        break;
                    case ScanStatus.Error:
                        errors++;
                        break;
                }

                if (searched % 25 == 0)
                {
                    _store.Save();
                }

                if (downloads >= Math.Max(1, config.MaxDownloadsPerRun))
                {
                    _activity.Info($"Reached {config.MaxDownloadsPerRun} downloads for this run; stopping");
                    break;
                }

                // Out of downloads (refused, or the last one used them up): stop instead of searching on.
                if (_client.DownloadsBlockedUntil is DateTime until)
                {
                    _activity.Info($"Daily download limit used up until {FormatUtc(until)}; stopping");
                    break;
                }
            }

            _store.Save();
            progress.Report(100);

            // Post-scan runs usually find nothing new; only mention them when they did something.
            if (only is not null)
            {
                _activity.Info($"Re-search of {label} done: {downloads} downloaded, {notFound} with none available, {errors} failed"
                    + (notAnalyzed.Count > 0 ? $", {notAnalyzed.Count} not scanned by Jellyfin yet" : string.Empty));
            }
            else if (!newItemsOnly || searched > 0)
            {
                _activity.Info($"{(newItemsOnly ? "New videos checked" : "Done")}: {downloads} downloaded, {notFound} with none available, {errors} failed");
            }

            await _notifier.DownloadsAsync(downloaded, cancellationToken).ConfigureAwait(false);
            return new RunResult(true, false, notAnalyzed);
        }
        finally
        {
            _runLock.Release();
        }
    }

    /// <summary>Starts a run without waiting for it; errors are logged rather than lost.</summary>
    /// <param name="newItemsOnly">Only look at videos never checked before.</param>
    public void RunInBackground(bool newItemsOnly)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(newItemsOnly, new Progress<double>(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _activity.Error("Run failed", ex);
            }
        });
    }

    /// <summary>Formats a UTC time for log messages.</summary>
    /// <param name="utc">The time.</param>
    /// <returns>For example "2026-10-11 14:30 UTC".</returns>
    internal static string FormatUtc(DateTime utc)
        => utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    /// <summary>Works out whether a video that still needs a subtitle should be searched for now.</summary>
    /// <param name="previous">The last result for the video, if any.</param>
    /// <param name="config">Settings.</param>
    /// <param name="now">Current time (UTC).</param>
    /// <param name="fileExists">Checks whether a file exists.</param>
    /// <param name="isRecent">The video was added or released recently (see <see cref="IsRecent"/>).</param>
    /// <returns>True to search.</returns>
    internal static bool ShouldSearch(ScanRecord? previous, PluginConfiguration config, DateTime now, Func<string, bool> fileExists, bool isRecent = false)
    {
        switch (previous?.Status)
        {
            case null:
            case ScanStatus.AlreadyHas:
                return true;

            // We saved a file and Jellyfin just hasn't picked it up yet, unless the file has since been deleted.
            case ScanStatus.Downloaded:
                return previous.SavedPath is not null && !fileExists(previous.SavedPath);

            case ScanStatus.NotFound:
                var wait = isRecent ? RecentRecheckAfter : TimeSpan.FromDays(Math.Max(1, config.RecheckAfterDays));
                return previous.LastChecked <= now - wait + Slack;

            // Out of downloads last time: nothing was wrong with the video, so try again on the next run.
            case ScanStatus.Error when previous.Detail?.StartsWith("Quota", StringComparison.Ordinal) == true:
                return true;

            default:
                return previous.LastChecked <= now - ErrorRetryAfter + Slack;
        }
    }

    /// <summary>Works out whether a video was added to Jellyfin or first aired recently.</summary>
    /// <param name="dateCreated">When Jellyfin added it (UTC).</param>
    /// <param name="premiereDate">When it was released or aired (UTC), if known.</param>
    /// <param name="now">Current time (UTC).</param>
    /// <returns>True when either is within the last two weeks.</returns>
    internal static bool IsRecent(DateTime dateCreated, DateTime? premiereDate, DateTime now)
    {
        var newest = premiereDate is DateTime p && p > dateCreated ? p : dateCreated;
        return newest >= now - RecentWindow;
    }

    /// <summary>
    /// Checks one video. Returns null when nothing changed and no record needs writing.
    /// A download is also added to <paramref name="downloaded"/>, for Discord.
    /// </summary>
    private async Task<ScanRecord?> ProcessAsync(Video video, ScanRecord? previous, PluginConfiguration config, List<DownloadedSubtitle> downloaded, HashSet<Guid> notAnalyzed, CancellationToken cancellationToken)
    {
        var language = string.IsNullOrWhiteSpace(config.ForcedLanguage) ? "eng" : config.ForcedLanguage.Trim();
        var state = _inspector.Inspect(video, language);

        // Not probed yet (e.g. just added): we can't see its embedded tracks, so don't guess. Try again later.
        if (!state.IsAnalyzed)
        {
            notAnalyzed.Add(video.Id);
            return null;
        }

        // Local check first: never hit the API for a video that already has what it needs.
        var need = Need.Nothing;
        if (state.AudioIsTarget && !state.HasForced)
        {
            need = Need.Forced;
        }
        else if (!state.AudioIsTarget && config.DownloadFullWhenAudioForeign && !state.HasFull)
        {
            need = Need.Full;
        }

        if (need == Need.Nothing)
        {
            return previous?.Status == ScanStatus.AlreadyHas ? null : Record(video, ScanStatus.AlreadyHas, Describe(state));
        }

        var now = DateTime.UtcNow;
        if (!ShouldSearch(previous, config, now, File.Exists, IsRecent(video.DateCreated, video.PremiereDate, now)))
        {
            return null;
        }

        // Only now look at the disk (the search hashes the file). Checking every video up front meant thousands of
        // slow file checks on a network share after every library scan, almost all for videos that needed nothing.
        if (!File.Exists(video.Path))
        {
            return null;
        }

        var wantForced = need == Need.Forced;
        var query = _inspector.BuildQuery(video, language, wantForced ? ForeignPartsFilter.Only : ForeignPartsFilter.Exclude);
        if (query is null)
        {
            return null;
        }

        try
        {
            var results = await _client.SearchAsync(query, cancellationToken).ConfigureAwait(false);
            // A title-only search can match the wrong film or show, so then only trust exact file-hash matches.
            var best = SubtitleRanker.PickBest(results, query.Language, wantForced, video.Path, config, requireHash: !query.HasStrongId);
            if (best is null)
            {
                return Record(video, ScanStatus.NotFound, (wantForced ? "No forced " : "No full ") + language + " subtitle found");
            }

            // Pick the folder before downloading: a download counts against the allowance even if saving fails.
            var folder = _saver.ResolveFolder(video, config.SaveLocation);

            var (content, remaining) = await _client.DownloadAsync(best.File.FileId, cancellationToken).ConfigureAwait(false);
            string savedPath;
            await using (content.ConfigureAwait(false))
            {
                savedPath = await _saver.SaveAsync(
                    video,
                    folder,
                    content,
                    _inspector.ToThreeLetter(query.Language),
                    wantForced,
                    best.Entry.Attributes.HearingImpaired,
                    cancellationToken).ConfigureAwait(false);
            }

            _providerManager.QueueRefresh(
                video.Id,
                new MetadataRefreshOptions(new DirectoryService(_fileSystem)),
                RefreshPriority.Normal);

            var record = Record(video, ScanStatus.Downloaded, (wantForced ? "Forced: " : "Full: ") + best.Entry.Attributes.Release);
            record.SavedPath = savedPath;
            downloaded.Add(new DownloadedSubtitle(
                video.Id,
                record.Name,
                wantForced,
                language,
                best.Entry.Attributes.MovieHashMatch == true,
                remaining));
            _activity.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Downloaded {0} {1} subtitle for {2} ({3}{4}){5}",
                wantForced ? "forced" : "full",
                language,
                record.Name,
                best.Entry.Attributes.Release,
                best.Entry.Attributes.MovieHashMatch == true ? ", hash match" : string.Empty,
                remaining is int left ? $"; {left} downloads left today" : string.Empty));
            return record;
        }
        catch (DownloadQuotaExceededException ex)
        {
            _activity.Warning(ex.Message);
            return Record(video, ScanStatus.Error, "Quota reached, will retry next run");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _activity.Error("Failed for " + Record(video, ScanStatus.Error, string.Empty).Name, ex);
            return Record(video, ScanStatus.Error, ex.Message);
        }
    }

    /// <summary>
    /// Lists the videos to re-search for a picked item: a show or season gives its episodes, a movie or
    /// episode gives itself. Library and movie/episode settings don't apply: the user asked for this one.
    /// </summary>
    /// <param name="item">A series, season, movie or episode.</param>
    /// <returns>The videos, which may be empty.</returns>
    public List<Video> GetVideosFor(BaseItem item)
    {
        IEnumerable<BaseItem> items = item switch
        {
            Video v => [v],
            Folder f => _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Episode, BaseItemKind.Movie],
                IsVirtualItem = false,
                Recursive = true,
                AncestorIds = [f.Id],
            }),
            _ => []
        };

        return items
            .OfType<Video>()
            .Where(v => v.VideoType == VideoType.VideoFile && !string.IsNullOrEmpty(v.Path))
            .OrderBy(v => (v as MediaBrowser.Controller.Entities.TV.Episode)?.ParentIndexNumber ?? 0)
            .ThenBy(v => (v as MediaBrowser.Controller.Entities.TV.Episode)?.IndexNumber ?? 0)
            .ToList();
    }

    // Whether GetVideos lists every video file Jellyfin has: all libraries, movies and episodes.
    private static bool CoversEverything(PluginConfiguration config)
        => config.ScanMovies && config.ScanEpisodes
            && !(config.LibraryIds ?? []).Any(s => Guid.TryParse(s, out var g) && !g.Equals(Guid.Empty));

    private List<Video> GetVideos(PluginConfiguration config)
    {
        var types = new List<BaseItemKind>();
        if (config.ScanMovies)
        {
            types.Add(BaseItemKind.Movie);
        }

        if (config.ScanEpisodes)
        {
            types.Add(BaseItemKind.Episode);
        }

        if (types.Count == 0)
        {
            return [];
        }

        var query = new InternalItemsQuery
        {
            IncludeItemTypes = types.ToArray(),
            IsVirtualItem = false,
            Recursive = true,
        };

        var libraryIds = (config.LibraryIds ?? [])
            .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
            .Where(g => !g.Equals(Guid.Empty))
            .ToArray();
        if (libraryIds.Length > 0)
        {
            // Jellyfin throws if any id no longer exists, so drop libraries that were deleted since they were picked.
            var existing = libraryIds.Where(id => _libraryManager.GetItemById(id) is Folder).ToArray();
            if (existing.Length == 0)
            {
                _activity.Warning("None of the selected libraries exist any more; pick them again in the plugin settings");
                return [];
            }

            query.AncestorIds = existing;
        }

        return _libraryManager.GetItemList(query)
            .OfType<Video>()
            // Whether the file is really there is checked only for videos that need a search (see ProcessAsync).
            .Where(v => v.VideoType == VideoType.VideoFile && !string.IsNullOrEmpty(v.Path))
            .ToList();
    }

    private static string Describe(SubtitleState s)
        => s.AudioIsTarget ? "Has forced subtitle" : $"Audio is {s.AudioLanguage}; has full subtitle";

    private static ScanRecord Record(Video video, ScanStatus status, string detail) => new()
    {
        Name = video is MediaBrowser.Controller.Entities.TV.Episode e
            ? $"{e.SeriesName} S{e.ParentIndexNumber:00}E{e.IndexNumber:00} - {e.Name}"
            : $"{video.Name} ({video.ProductionYear})",
        LastChecked = DateTime.UtcNow,
        Status = status,
        Detail = detail
    };
}

/// <summary>What a run did.</summary>
/// <param name="Ran">The run went ahead.</param>
/// <param name="WasBusy">It didn't, because another check was already running.</param>
/// <param name="NotAnalyzed">Videos skipped because Jellyfin hadn't scanned their audio and subtitle tracks yet.</param>
public sealed record RunResult(bool Ran, bool WasBusy, IReadOnlyCollection<Guid> NotAnalyzed)
{
    /// <summary>Gets the result of a run that didn't start because another was running.</summary>
    public static RunResult Busy { get; } = new(false, true, []);

    /// <summary>Gets the result of a run that couldn't do anything (no key, no login, or out of downloads).</summary>
    public static RunResult NotRun { get; } = new(false, false, []);
}
