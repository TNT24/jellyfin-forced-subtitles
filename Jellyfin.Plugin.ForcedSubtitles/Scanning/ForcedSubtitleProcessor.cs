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

    // How many subtitles to try for one video when they turn out not to fit its length. Each uses up a download.
    private const int MaxAttempts = 3;

    // How many existing subtitles to check per run. The first check of a video reads all of it, which can take minutes.
    private const int MaxTimingChecksPerRun = 40;

    private readonly ILibraryManager _libraryManager;
    private readonly SubtitleSaver _saver;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly OpenSubtitlesClient _client;
    private readonly SubtitleInspector _inspector;
    private readonly ScanStore _store;
    private readonly TimingChecker _timing;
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
    /// <param name="timing">Timing checker.</param>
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
        TimingChecker timing,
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
        _timing = timing;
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
        => RunCoreAsync(newItemsOnly, null, null, false, progress, cancellationToken);

    /// <summary>
    /// Searches again for the given videos straight away, ignoring when they were last searched.
    /// Waits for a check that is already running to finish first.
    /// </summary>
    /// <param name="label">What was picked, for the log (e.g. the show's name).</param>
    /// <param name="videos">The videos to search for.</param>
    /// <param name="better">Also look for something better than the subtitles they have.</param>
    public void ResearchInBackground(string label, IReadOnlyList<Video> videos, bool better = false)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await RunCoreAsync(false, videos, label, better, new Progress<double>(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _activity.Error("Re-search failed", ex);
            }
        });
    }

    /// <summary>
    /// Deletes a video's subtitle and remembers not to use it again: the one this plugin downloaded or, if there
    /// is none, the subtitle files the video already had (see <see cref="GetExistingFiles"/>).
    /// </summary>
    /// <param name="video">The video.</param>
    /// <returns>False if there is nothing that can be deleted.</returns>
    public bool RejectSubtitle(Video video)
    {
        if (_store.Get(video.Id) is not { Status: ScanStatus.Downloaded, SavedPath: string path } record)
        {
            return RejectExisting(video);
        }

        var timing = File.Exists(path) ? SubtitleTiming.Fingerprint(File.ReadAllBytes(path)) : null;
        _saver.Delete(path);
        _store.Reject(video.Id, record, timing);
        _activity.Info($"Subtitle for {record.Name} marked as wrong; it won't be used again");
        QueueRefresh(video);
        return true;
    }

    /// <summary>
    /// Checks existing subtitles against the tracks inside their videos. Ones that are off by a steady amount are
    /// corrected; ones that can't be are marked, and stay until <see cref="ReplaceAsync"/> finds another.
    /// </summary>
    private async Task FixTimingAsync(IReadOnlyList<Video> videos, PluginConfiguration config, bool again, CancellationToken cancellationToken)
    {
        var language = string.IsNullOrWhiteSpace(config.ForcedLanguage) ? "eng" : config.ForcedLanguage.Trim();
        int looked = 0, corrected = 0, wrong = 0;
        foreach (var video in videos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (looked >= MaxTimingChecksPerRun)
            {
                _activity.Info($"Checked the timing of {looked} subtitles; the next run carries on");
                break;
            }

            var record = _store.Get(video.Id);
            var own = record is { Status: ScanStatus.Downloaded, SavedPath: not null };
            if (record is null || !(own || (record.Status == ScanStatus.AlreadyHas && config.AutoFixOthers)))
            {
                continue;
            }

            // Cheap checks first: this goes through every video.
            if (record.TimingChecked is not null && !again)
            {
                continue;
            }

            try
            {
                var files = own ? [record.SavedPath!] : GetExistingFiles(video);
                if (files.Count != 1 || !files[0].EndsWith(".srt", StringComparison.OrdinalIgnoreCase) || !File.Exists(files[0]) || !File.Exists(video.Path))
                {
                    continue;
                }

                var path = files[0];
                var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                TimingResult result = default;
                if (_timing.CanCheck(video, language))
                {
                    looked++;
                    result = TimingChecker.Check(bytes, await _timing.ReadTracksAsync(video, language, cancellationToken).ConfigureAwait(false));
                }

                if (result.Verdict == TimingVerdict.Fixable)
                {
                    var moved = SubtitleTiming.Retime(bytes, result.Scale, result.Offset);
                    if (SubtitleTiming.RunsPastEnd(moved, GetRuntime(video)))
                    {
                        // Lines up where they overlap, but was made for something longer.
                        result = new TimingResult(TimingVerdict.Bad);
                    }
                    else
                    {
                        if (!own)
                        {
                            _saver.Backup(video, path);
                        }

                        _saver.Overwrite(path, moved);
                        bytes = moved;
                        corrected++;
                        _activity.Info($"Corrected the subtitle for {record.Name}: {TimingChecker.Describe(result)}");
                        QueueRefresh(video);
                    }
                }

                // Nothing proves a subtitle right that carries on after the end.
                var tooLong = result.Verdict != TimingVerdict.Good && SubtitleTiming.RunsPastEnd(bytes, GetRuntime(video));
                if (result.Verdict == TimingVerdict.Bad || tooLong)
                {
                    var problem = tooLong ? "it runs on after the video ends" : "it was made for a different cut";
                    _activity.Info($"The subtitle for {record.Name} doesn't fit: {problem}. It stays until another is found");
                    _store.Update(video.Id, record, r =>
                    {
                        r.TimingChecked = SubtitleTiming.Fingerprint(bytes);
                        r.NeedsReplacement = true;
                        r.Warning = problem + "; kept until another is found";
                    });
                    wrong++;
                    continue;
                }

                _store.Update(video.Id, record, r =>
                {
                    r.TimingChecked = SubtitleTiming.Fingerprint(bytes);
                    if (result.Verdict is TimingVerdict.Good or TimingVerdict.Fixable)
                    {
                        r.Warning = null;
                        r.NeedsReplacement = false;
                        r.MatchReason = result.Verdict == TimingVerdict.Good ? WithTiming(r.MatchReason, "timing checked") : WithTiming(r.MatchReason, TimingChecker.Describe(result));
                    }
                });
                if (again)
                {
                    _activity.Info($"Timing of the subtitle for {record.Name}: " + result.Verdict switch
                    {
                        TimingVerdict.Good => "lines up",
                        TimingVerdict.Fixable => "corrected",
                        _ => "can't be checked, as the video has no subtitle track to compare it with or they have too little in common"
                    });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _activity.Error("Could not check the timing of the subtitle for " + record.Name, ex);
                _store.Update(video.Id, record, r => r.TimingChecked = "failed");
            }
        }

        if (looked > 0 || wrong > 0)
        {
            _store.Save();
            _activity.Info($"Timing check done: {looked} compared, {corrected} corrected, {wrong} to replace");
        }
    }

    // An exact match is recognised by its reason, so that stays as it is.
    private static string WithTiming(string? reason, string timing)
        => reason is null ? timing : reason == SubtitleRanker.ExactMatch || reason.Contains(timing, StringComparison.Ordinal) ? reason : reason + ", " + timing;

    /// <summary>Lists the subtitle files <see cref="RejectSubtitle"/> would delete for a video with no download on record.</summary>
    /// <param name="video">The video.</param>
    /// <returns>Their paths.</returns>
    public List<string> GetExistingFiles(Video video)
    {
        var language = Plugin.Instance?.Configuration.ForcedLanguage;
        return _inspector.GetReplaceableFiles(video, string.IsNullOrWhiteSpace(language) ? "eng" : language.Trim());
    }

    private bool RejectExisting(Video video)
    {
        var files = GetExistingFiles(video);
        if (files.Count == 0)
        {
            return false;
        }

        // Where they came from isn't known, so they are recognised by their timing if a search finds them again.
        var timings = files.Select(f => SubtitleTiming.Fingerprint(File.ReadAllBytes(f))).Distinct().ToArray();
        foreach (var file in files)
        {
            _saver.Backup(video, file);
            _saver.Delete(file);
        }

        var name = Record(video, ScanStatus.Rejected, string.Empty).Name;
        _store.RejectExisting(video.Id, name, [.. files], timings);
        _activity.Info($"Existing subtitle for {name} marked as wrong; it won't be used again");
        QueueRefresh(video);
        return true;
    }

    /// <summary>
    /// Checks the subtitles videos already have against the current matching rules, in the background. Doubtful ones
    /// are flagged in the results; nothing is deleted or downloaded.
    /// </summary>
    public void RecheckInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await RecheckAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _activity.Error("Re-check of existing subtitles failed", ex);
            }
        });
    }

    private async Task RecheckAsync()
    {
        if (!await _runLock.WaitAsync(0).ConfigureAwait(false))
        {
            _activity.Info("A check is already running; try the re-check again when it finishes");
            return;
        }

        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var language = string.IsNullOrWhiteSpace(config.ForcedLanguage) ? "eng" : config.ForcedLanguage.Trim();
            var videos = _inspector.WithOtherVersions(GetVideos(config));
            _activity.Info($"Re-checking the existing subtitles of {videos.Count} videos");

            int looked = 0, flagged = 0, failed = 0;
            foreach (var video in videos)
            {
                try
                {
                    var record = _store.Get(video.Id);
                    string? warning, reason = null;
                    if (record is { Status: ScanStatus.Downloaded, SavedPath: string path })
                    {
                        if (!File.Exists(path))
                        {
                            continue;
                        }

                        (warning, reason) = await RecheckDownloadAsync(video, record, path, language).ConfigureAwait(false);
                    }
                    else
                    {
                        // Not on record as ours, so where it came from isn't known. Its length can still be compared.
                        var files = _inspector.GetSubtitleFiles(video, language).Where(File.Exists).ToList();
                        if (files.Count == 0)
                        {
                            continue;
                        }

                        var tooLong = files.FirstOrDefault(f => SubtitleTiming.RunsPastEnd(File.ReadAllBytes(f), GetRuntime(video)));
                        warning = tooLong is null ? null : $"{Path.GetFileName(tooLong)} runs on after the video ends";
                    }

                    looked++;
                    if (record is not null)
                    {
                        _store.Update(video.Id, record, r =>
                        {
                            // The timing check found it doesn't fit, which this check can't see.
                            r.Warning = warning is null && r.NeedsReplacement ? r.Warning : warning;
                            r.MatchReason = reason ?? r.MatchReason;
                        });
                    }

                    if (warning is not null)
                    {
                        flagged++;
                        _activity.Warning($"Subtitle for {Record(video, ScanStatus.AlreadyHas, string.Empty).Name} may not fit: {warning}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    _activity.Error("Could not re-check " + video.Name, ex);
                }
            }

            _store.Save();
            _activity.Info($"Re-check done: {looked} looked at, {flagged} may not fit" + (failed > 0 ? $", {failed} failed" : string.Empty));
        }
        finally
        {
            _runLock.Release();
        }
    }

    private async Task<(string? Warning, string? Reason)> RecheckDownloadAsync(Video video, ScanRecord record, string path, string language)
    {
        if (SubtitleTiming.RunsPastEnd(await File.ReadAllBytesAsync(path).ConfigureAwait(false), GetRuntime(video)))
        {
            return ("runs on after the video ends", null);
        }

        // Look it up again for its frame rate and whether it matches the file exactly. Searches are free.
        var query = _inspector.BuildQuery(video, language, IsForcedDownload(record) ? ForeignPartsFilter.Only : ForeignPartsFilter.Exclude);
        var results = query is null ? [] : await _client.SearchAsync(query, CancellationToken.None).ConfigureAwait(false);

        // No longer listed: its release name still says something.
        var attributes = FindDownloaded(results, record)?.Attributes ?? new SubtitleAttributes { Release = ScanStore.GetRelease(record) };
        return SubtitleRanker.Check(attributes, _inspector.GetDetails(video));
    }

    private static bool IsForcedDownload(ScanRecord record) => record.Detail?.StartsWith("Forced", StringComparison.Ordinal) == true;

    // The subtitle a record is about, found by release name if it is from before file ids were remembered.
    private static SubtitleEntry? FindDownloaded(IReadOnlyList<SubtitleEntry> results, ScanRecord record)
    {
        if (record.FileId is int id)
        {
            return results.FirstOrDefault(r => r.Attributes.Files.Any(f => f.FileId == id));
        }

        var release = ScanStore.GetRelease(record);
        return results
            .Where(r => release is not null && string.Equals(r.Attributes.Release, release, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Attributes.MovieHashMatch == true)
            .FirstOrDefault();
    }

    /// <summary>Works out whether to look for a subtitle made for the exact file, to replace a downloaded one.</summary>
    /// <param name="record">The last result for the video.</param>
    /// <param name="config">Settings.</param>
    /// <param name="now">Current time (UTC).</param>
    /// <param name="isRecent">The video was added or released recently (see <see cref="IsRecent"/>).</param>
    /// <returns>True to look.</returns>
    internal static bool ShouldUpgrade(ScanRecord? record, PluginConfiguration config, DateTime now, bool isRecent)
        => config.UpgradeRecent
            && isRecent
            && record is { Status: ScanStatus.Downloaded, SavedPath: not null }
            && record.MatchReason != SubtitleRanker.ExactMatch
            && (record.UpgradeChecked ?? record.LastChecked) <= now - RecentRecheckAfter + Slack;

    /// <summary>
    /// Replaces the subtitles of recent videos where one made for the exact file has turned up since.
    /// </summary>
    /// <returns>How many were replaced.</returns>
    private async Task<int> UpgradeRecentAsync(IReadOnlyList<Video> videos, PluginConfiguration config, int maxDownloads, List<DownloadedSubtitle> downloaded, CancellationToken cancellationToken)
    {
        var language = string.IsNullOrWhiteSpace(config.ForcedLanguage) ? "eng" : config.ForcedLanguage.Trim();
        int replaced = 0, used = 0;
        foreach (var video in videos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (used >= maxDownloads || _client.DownloadsBlockedUntil is not null)
            {
                break;
            }

            var now = DateTime.UtcNow;
            var record = _store.Get(video.Id);
            if (!ShouldUpgrade(record, config, now, IsRecent(video.DateCreated, video.PremiereDate, now)))
            {
                continue;
            }

            try
            {
                // Leave it alone if it is gone, or was changed after we saved it: someone may have fixed its timing.
                var oldPath = record!.SavedPath!;
                if (!File.Exists(oldPath) || !File.Exists(video.Path) || File.GetLastWriteTimeUtc(oldPath) > record.LastChecked.AddMinutes(10))
                {
                    continue;
                }

                var forced = IsForcedDownload(record);
                var query = _inspector.BuildQuery(video, language, forced ? ForeignPartsFilter.Only : ForeignPartsFilter.Exclude);
                if (query is null)
                {
                    continue;
                }

                var results = await _client.SearchAsync(query, cancellationToken).ConfigureAwait(false);
                var alreadyExact = FindDownloaded(results, record)?.Attributes.MovieHashMatch == true;
                _store.Update(video.Id, record, r =>
                {
                    r.UpgradeChecked = now;
                    r.MatchReason = alreadyExact ? SubtitleRanker.ExactMatch : r.MatchReason;
                });
                if (alreadyExact)
                {
                    continue;
                }

                var best = SubtitleRanker.PickBest(
                    results,
                    query.Language,
                    forced,
                    _inspector.GetDetails(video),
                    config,
                    requireHash: true,
                    new RejectedSubtitles(record.RejectedFileIds, record.RejectedReleases));
                if (best is null)
                {
                    continue;
                }

                used++;
                var (content, remaining) = await _client.DownloadAsync(best.File.FileId, cancellationToken).ConfigureAwait(false);
                using var copy = new MemoryStream();
                await using (content.ConfigureAwait(false))
                {
                    await content.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                }

                if (SubtitleTiming.RunsPastEnd(copy.ToArray(), GetRuntime(video))
                    || record.RejectedTimings.Contains(SubtitleTiming.Fingerprint(copy.ToArray())))
                {
                    _store.Update(video.Id, record, r => r.RejectedFileIds = [.. r.RejectedFileIds, best.File.FileId]);
                    continue;
                }

                // Marked as wrong in the meantime: the search that started takes it from here.
                if (!ReferenceEquals(_store.Get(video.Id), record))
                {
                    continue;
                }

                copy.Position = 0;
                var path = await _saver.ReplaceAsync(
                    video,
                    oldPath,
                    copy,
                    _inspector.ToThreeLetter(query.Language),
                    forced,
                    best.Entry.Attributes.HearingImpaired,
                    cancellationToken).ConfigureAwait(false);

                var updated = Record(video, ScanStatus.Downloaded, (forced ? "Forced: " : "Full: ") + best.Entry.Attributes.Release);
                updated.SavedPath = path;
                updated.FileId = best.File.FileId;
                updated.MatchReason = best.Reason;
                _store.Set(video.Id, updated);
                _store.Save();
                QueueRefresh(video);
                replaced++;
                downloaded.Add(new DownloadedSubtitle(video.Id, updated.Name, forced, language, true, remaining));
                _activity.Info($"Replaced the subtitle for {updated.Name} with one made for this exact file ({best.Entry.Attributes.Release})");
            }
            catch (DownloadQuotaExceededException ex)
            {
                _activity.Warning(ex.Message);
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _activity.Error("Could not look for a better subtitle for " + video.Name, ex);
            }
        }

        return replaced;
    }

    private static string GetReason(RankedSubtitle subtitle, TimingResult timing) => timing.Verdict switch
    {
        TimingVerdict.Good => WithTiming(subtitle.Reason, "timing checked"),
        TimingVerdict.Fixable => WithTiming(subtitle.Reason, TimingChecker.Describe(timing)),
        _ => subtitle.Reason
    };

    /// <summary>
    /// Downloads candidates in turn until one fits, correcting its timing if needed. Each one uses up a download.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <param name="language">The wanted language.</param>
    /// <param name="candidates">What to try, best first.</param>
    /// <param name="rejectedTimings">Timings already known not to fit.</param>
    /// <param name="config">Settings.</param>
    /// <param name="unfit">Gets the file ids that don't fit.</param>
    /// <param name="unproven">
    /// Null to accept a subtitle that can't be checked. Otherwise only an exact match or confirmed timing will do, and
    /// this gets the file ids that were neither.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The subtitle, or null if none fits.</returns>
    private async Task<(RankedSubtitle? Best, byte[] Bytes, TimingResult Timing, int? Remaining)> FetchAsync(
        Video video,
        string language,
        IEnumerable<RankedSubtitle> candidates,
        IReadOnlyCollection<string> rejectedTimings,
        PluginConfiguration config,
        List<int> unfit,
        List<int>? unproven,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<List<double>>? tracks = null;
        int? remaining = null;
        foreach (var candidate in candidates.Take(MaxAttempts))
        {
            (var content, remaining) = await _client.DownloadAsync(candidate.File.FileId, cancellationToken).ConfigureAwait(false);
            byte[] bytes;
            await using (content.ConfigureAwait(false))
            {
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                bytes = copy.ToArray();
            }

            var exact = candidate.Entry.Attributes.MovieHashMatch == true;
            var wasRejected = rejectedTimings.Contains(SubtitleTiming.Fingerprint(bytes));
            TimingResult timing = default;
            if (!wasRejected && config.AutoFixTiming && !exact)
            {
                tracks ??= await _timing.ReadTracksAsync(video, language, cancellationToken).ConfigureAwait(false);
                timing = TimingChecker.Check(bytes, tracks);
                if (timing.Verdict == TimingVerdict.Fixable)
                {
                    bytes = SubtitleTiming.Retime(bytes, timing.Scale, timing.Offset);

                    // The one marked wrong may have been corrected like this before.
                    wasRejected = rejectedTimings.Contains(SubtitleTiming.Fingerprint(bytes));
                }
            }

            var tooLong = SubtitleTiming.RunsPastEnd(bytes, GetRuntime(video));
            var unconfirmed = timing.Verdict == TimingVerdict.Unknown && (candidate.NeedsTimingCheck || (unproven is not null && !exact));
            if (!wasRejected && !unconfirmed && !tooLong && timing.Verdict != TimingVerdict.Bad)
            {
                return (candidate, bytes, timing, remaining);
            }

            (unproven is not null && unconfirmed && !wasRejected && !tooLong ? unproven : unfit).Add(candidate.File.FileId);
            _activity.Info($"Skipped {candidate.Entry.Attributes.Release} for {Record(video, ScanStatus.NotFound, string.Empty).Name}: " + (wasRejected ? "it has the same timing as one marked wrong"
                : timing.Verdict == TimingVerdict.Bad ? "it was made for a different cut"
                : tooLong ? "it runs on after the video ends"
                : "its timing could not be confirmed"));
        }

        return (null, [], default, remaining);
    }

    /// <summary>Works out whether to look for a replacement for a subtitle that doesn't fit.</summary>
    /// <param name="record">The last result for the video.</param>
    /// <param name="config">Settings.</param>
    /// <param name="now">Current time (UTC).</param>
    /// <param name="isRecent">The video was added or released recently (see <see cref="IsRecent"/>).</param>
    /// <returns>True to look.</returns>
    internal static bool ShouldReplace(ScanRecord? record, PluginConfiguration config, DateTime now, bool isRecent)
        => record is { NeedsReplacement: true }
            && (record.ReplacementChecked is not DateTime last
                || last <= now - (isRecent ? RecentRecheckAfter : TimeSpan.FromDays(Math.Max(1, config.RecheckAfterDays))) + Slack);

    /// <summary>
    /// Replaces subtitles that don't fit or, if the user asked, ones where something better is available. The old
    /// file is only removed once the new one has been downloaded and checked, and a copy of it is kept.
    /// </summary>
    /// <returns>How many were replaced, and how many downloads were used.</returns>
    private async Task<(int Replaced, int Used)> ReplaceAsync(IReadOnlyList<Video> videos, PluginConfiguration config, int maxDownloads, bool asked, List<DownloadedSubtitle> downloaded, CancellationToken cancellationToken)
    {
        var language = string.IsNullOrWhiteSpace(config.ForcedLanguage) ? "eng" : config.ForcedLanguage.Trim();
        int replaced = 0, used = 0;
        foreach (var video in videos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (used >= maxDownloads || _client.DownloadsBlockedUntil is not null)
            {
                break;
            }

            var now = DateTime.UtcNow;
            var record = _store.Get(video.Id);
            var own = record is { Status: ScanStatus.Downloaded, SavedPath: string saved } && File.Exists(saved);
            if (record?.Status is not (ScanStatus.Downloaded or ScanStatus.AlreadyHas)
                || (!asked && (!ShouldReplace(record, config, now, IsRecent(video.DateCreated, video.PremiereDate, now)) || !(own || config.AutoFixOthers))))
            {
                continue;
            }

            void Tell(string message)
            {
                if (asked)
                {
                    _activity.Info($"{record.Name}: {message}");
                }
            }

            List<int> unfit = [], unproven = [];
            try
            {
                var files = own ? [record.SavedPath!] : GetExistingFiles(video);
                if (files.Count != 1 || !File.Exists(files[0]) || !File.Exists(video.Path))
                {
                    Tell("there isn't a single subtitle file to replace");
                    continue;
                }

                var oldPath = files[0];
                var forced = own ? IsForcedDownload(record) : _inspector.Inspect(video, language).AudioIsTarget;
                if (!asked && !own && !forced && !config.DownloadFullWhenAudioForeign)
                {
                    continue;
                }

                // How good is the current one?
                var old = await File.ReadAllBytesAsync(oldPath, cancellationToken).ConfigureAwait(false);
                var oldTiming = SubtitleTiming.Fingerprint(old);
                var isSrt = oldPath.EndsWith(".srt", StringComparison.OrdinalIgnoreCase);
                var canCheck = config.AutoFixTiming && _timing.CanCheck(video, language);
                var verdict = isSrt && canCheck
                    ? TimingChecker.Check(old, await _timing.ReadTracksAsync(video, language, cancellationToken).ConfigureAwait(false)).Verdict
                    : TimingVerdict.Unknown;
                var wrong = verdict is TimingVerdict.Bad or TimingVerdict.Fixable
                    || (verdict != TimingVerdict.Good && SubtitleTiming.RunsPastEnd(old, GetRuntime(video)));
                if (!wrong && record.NeedsReplacement)
                {
                    if (oldTiming != record.TimingChecked)
                    {
                        // Someone has fixed it since.
                        _store.Update(video.Id, record, r =>
                        {
                            r.NeedsReplacement = false;
                            r.Warning = null;
                            r.TimingChecked = oldTiming;
                        });
                    }
                    else
                    {
                        // The tracks could be read when it was marked, but not now.
                        wrong = true;
                    }
                }

                if (!wrong && !asked)
                {
                    continue;
                }

                var query = _inspector.BuildQuery(video, language, forced ? ForeignPartsFilter.Only : ForeignPartsFilter.Exclude);
                if (query is null)
                {
                    Tell("there isn't enough information about it to search");
                    continue;
                }

                var results = await _client.SearchAsync(query, cancellationToken).ConfigureAwait(false);
                _store.Update(video.Id, record, r => r.ReplacementChecked = now);
                var details = _inspector.GetDetails(video);
                if (own && !wrong)
                {
                    var current = FindDownloaded(results, record)?.Attributes ?? new SubtitleAttributes { Release = ScanStore.GetRelease(record) };
                    if (current.MovieHashMatch == true || record.MatchReason == SubtitleRanker.ExactMatch)
                    {
                        Tell("the current subtitle was made for this exact file, so there is nothing better");
                        continue;
                    }

                    // Timing that checks out counts for more than what the release name says.
                    wrong = verdict != TimingVerdict.Good && SubtitleRanker.Check(current, details).Problem is not null;
                }

                // A subtitle with nothing against it only makes way for an exact match or, if its own timing can't be
                // confirmed, one whose timing can.
                var exactOnly = !wrong && (verdict == TimingVerdict.Good || !canCheck);
                int[] skip = [.. record.RejectedFileIds, .. own && record.FileId is int id ? [id] : Array.Empty<int>(), .. wrong ? [] : record.TriedFileIds];
                var candidates = SubtitleRanker.Rank(
                    results,
                    query.Language,
                    forced,
                    details,
                    config,
                    exactOnly || !query.HasStrongId,
                    new RejectedSubtitles(skip, record.RejectedReleases),
                    canCheck);
                if (candidates.Count == 0)
                {
                    Tell($"nothing better found ({results.Count} looked at); the current subtitle stays");
                    continue;
                }

                if (!_saver.CanReplace(oldPath))
                {
                    _activity.Warning($"Can't replace the subtitle for {record.Name}: {Path.GetDirectoryName(oldPath)} can't be written to");
                    continue;
                }

                string[] rejectedTimings = wrong ? [.. record.RejectedTimings, oldTiming] : record.RejectedTimings;
                var (best, bytes, timing, remaining) = await FetchAsync(video, language, candidates, rejectedTimings, config, unfit, wrong ? null : unproven, cancellationToken).ConfigureAwait(false);
                used += unfit.Count + unproven.Count + (best is null ? 0 : 1);
                if (best is null)
                {
                    Tell("nothing better found; the current subtitle stays");
                    continue;
                }

                // Marked as wrong in the meantime: the search that started takes it from here.
                if (!ReferenceEquals(_store.Get(video.Id), record))
                {
                    continue;
                }

                if (SubtitleTiming.Fingerprint(bytes) == oldTiming)
                {
                    _store.Update(video.Id, record, r =>
                    {
                        r.MatchReason = GetReason(best, timing);
                        r.TriedFileIds = [.. r.TriedFileIds, best.File.FileId];
                    });
                    Tell("the best match is the subtitle it already has");
                    continue;
                }

                _saver.Backup(video, oldPath);
                string path;
                using (var content = new MemoryStream(bytes))
                {
                    path = await _saver.ReplaceAsync(
                        video,
                        oldPath,
                        content,
                        _inspector.ToThreeLetter(query.Language),
                        forced,
                        best.Entry.Attributes.HearingImpaired,
                        cancellationToken).ConfigureAwait(false);
                }

                var updated = Record(video, ScanStatus.Downloaded, (forced ? "Forced: " : "Full: ") + best.Entry.Attributes.Release);
                updated.SavedPath = path;
                updated.FileId = best.File.FileId;
                updated.MatchReason = GetReason(best, timing);
                updated.TimingChecked = SubtitleTiming.Fingerprint(bytes);
                if (wrong)
                {
                    updated.RejectedTimings = [oldTiming];
                    updated.RejectedFileIds = own && record.FileId is int oldId ? [oldId] : [];
                }

                _store.Set(video.Id, updated);
                _store.Save();
                QueueRefresh(video);
                replaced++;
                downloaded.Add(new DownloadedSubtitle(video.Id, updated.Name, forced, language, best.Entry.Attributes.MovieHashMatch == true, remaining));
                _activity.Info($"Replaced the subtitle for {updated.Name} with {best.Entry.Attributes.Release} ({updated.MatchReason})");
            }
            catch (DownloadQuotaExceededException ex)
            {
                _activity.Warning(ex.Message);
                _store.Update(video.Id, record, r => r.ReplacementChecked = null);
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _activity.Error("Could not replace the subtitle for " + record.Name, ex);
            }
            finally
            {
                // Remembered even if something failed, so they aren't downloaded again.
                if (unfit.Count + unproven.Count > 0 && _store.Get(video.Id) is ScanRecord latest)
                {
                    _store.Update(video.Id, latest, r =>
                    {
                        r.RejectedFileIds = [.. r.RejectedFileIds.Union(unfit)];
                        r.TriedFileIds = [.. r.TriedFileIds.Union(unproven)];
                    });
                }
            }
        }

        return (replaced, used);
    }

    private static TimeSpan? GetRuntime(Video video) => video.RunTimeTicks is long ticks ? TimeSpan.FromTicks(ticks) : null;

    private void QueueRefresh(Video video)
        => _providerManager.QueueRefresh(
            video.Id,
            new MetadataRefreshOptions(new DirectoryService(_fileSystem)),
            RefreshPriority.Normal);

    internal async Task<RunResult> RunCoreAsync(bool newItemsOnly, IReadOnlyList<Video>? only, string? label, bool better, IProgress<double> progress, CancellationToken cancellationToken)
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

            // Each version has its own subtitle, so "find better" is only about the one picked.
            var videos = better && only is not null ? only : _inspector.WithOtherVersions(only ?? GetVideos(config));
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
                _activity.Info($"{(better ? "Looking for a better subtitle" : "Searching again")} for {label} ({videos.Count} {(videos.Count == 1 ? "video" : "videos")})");
            }
            else if (!newItemsOnly)
            {
                _activity.Info($"Checking {videos.Count} videos");
            }

            // First, so that videos whose subtitle turns out wrong are searched for in the same run.
            if (!newItemsOnly && config.AutoFixTiming)
            {
                await FixTimingAsync(videos, config, only is not null, cancellationToken).ConfigureAwait(false);
            }

            int downloads = 0, searched = 0, notFound = 0, errors = 0, unfit = 0, covered = 0;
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
                var rejected = record is null ? RejectedSubtitles.None : new RejectedSubtitles(record.RejectedFileIds, record.RejectedReleases);
                if (only is not null && record?.Status is not (ScanStatus.Downloaded or ScanStatus.Rejected or ScanStatus.AlreadyHas))
                {
                    record = null;
                }

                var outcome = await ProcessAsync(video, record, rejected, config, downloaded, notAnalyzed, cancellationToken).ConfigureAwait(false);
                if (outcome?.Status == ScanStatus.AlreadyHas || (outcome is null && record?.Status is ScanStatus.Downloaded or ScanStatus.AlreadyHas))
                {
                    covered++;
                }

                if (outcome is null)
                {
                    continue;
                }

                searched++;
                unfit += outcome.RejectedFileIds.Length;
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

                if (downloads + unfit >= Math.Max(1, config.MaxDownloadsPerRun))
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

            // Last, so better subtitles never use up downloads that videos without any need.
            var left = Math.Max(1, config.MaxDownloadsPerRun) - downloads - unfit;
            int swapped = 0, replaced = 0;
            if (!newItemsOnly && (only is null || downloads == 0) && (better || config.AutoFixTiming))
            {
                (swapped, var used) = await ReplaceAsync(videos, config, left, better, downloaded, cancellationToken).ConfigureAwait(false);
                left -= used;
            }

            if (!newItemsOnly && only is null)
            {
                replaced = await UpgradeRecentAsync(videos, config, left, downloaded, cancellationToken).ConfigureAwait(false);
            }

            _store.Save();
            progress.Report(100);

            // Post-scan runs usually find nothing new; only mention them when they did something.
            if (better)
            {
                _activity.Info($"Search for a better subtitle for {label} done: " + (swapped > 0 ? "replaced" : downloads > 0 ? "downloaded one, as there was none" : "nothing changed"));
            }
            else if (only is not null)
            {
                _activity.Info($"Re-search of {label} done: {downloads} downloaded, {notFound} with none available, {errors} failed"
                    + (swapped > 0 ? $", {swapped} that didn't fit replaced" : string.Empty)
                    + (covered > swapped ? $", {covered - swapped} not searched because there is already a subtitle (use Find better or Wrong subtitle in the results to replace it)" : string.Empty)
                    + (notAnalyzed.Count > 0 ? $", {notAnalyzed.Count} not scanned by Jellyfin yet" : string.Empty));
            }
            else if (!newItemsOnly || searched > 0)
            {
                _activity.Info($"{(newItemsOnly ? "New videos checked" : "Done")}: {downloads} downloaded, {notFound} with none available, {errors} failed" + (swapped > 0 ? $", {swapped} that didn't fit replaced" : string.Empty) + (replaced > 0 ? $", {replaced} replaced with an exact match" : string.Empty));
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
            case ScanStatus.Rejected:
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
    private async Task<ScanRecord?> ProcessAsync(Video video, ScanRecord? previous, RejectedSubtitles rejected, PluginConfiguration config, List<DownloadedSubtitle> downloaded, HashSet<Guid> notAnalyzed, CancellationToken cancellationToken)
    {
        var language = string.IsNullOrWhiteSpace(config.ForcedLanguage) ? "eng" : config.ForcedLanguage.Trim();
        var state = _inspector.Inspect(video, language, previous is null ? null : [.. previous.RemovedPaths, previous.RemovedPath ?? string.Empty]);

        // Not probed yet (e.g. just added): we can't see its embedded tracks, so don't guess. Try again later.
        if (!state.IsAnalyzed)
        {
            // Listed under the main version, because that is the item new-video checks wait for.
            notAnalyzed.Add(_inspector.GetMainVersion(video).Id);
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
            // Our own download is what covers it: keep that record, so the user can still say it doesn't fit.
            return previous?.Status is ScanStatus.AlreadyHas or ScanStatus.Downloaded ? null : Record(video, ScanStatus.AlreadyHas, Describe(state));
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

        // Subtitles that turned out not to fit, remembered whatever happens next so they aren't downloaded again.
        var unfit = new List<int>();
        ScanRecord Result(ScanStatus status, string detail)
        {
            var record = Record(video, status, detail);
            record.RejectedFileIds = [.. unfit];
            return record;
        }

        try
        {
            var results = await _client.SearchAsync(query, cancellationToken).ConfigureAwait(false);
            // A title-only search can match the wrong film or show, so then only trust exact file-hash matches.
            var candidates = SubtitleRanker.Rank(results, query.Language, wantForced, _inspector.GetDetails(video), config, !query.HasStrongId, rejected, config.AutoFixTiming && _timing.CanCheck(video, language));
            var kind = (wantForced ? "forced " : "full ") + language + " subtitle";
            if (candidates.Count == 0)
            {
                return Result(ScanStatus.NotFound, results.Count == 0 ? $"No {kind} found" : $"No {kind} found that fits this file ({results.Count} looked at)");
            }

            // Pick the folder before downloading: a download counts against the allowance even if saving fails.
            var folder = _saver.ResolveFolder(video, config.SaveLocation);

            var (best, bytes, timing, remaining) = await FetchAsync(video, language, candidates, previous?.RejectedTimings ?? [], config, unfit, null, cancellationToken).ConfigureAwait(false);
            if (best is null)
            {
                return Result(ScanStatus.NotFound, $"No {kind} found that fits this file ({unfit.Count} tried)");
            }

            string savedPath;
            using (var content = new MemoryStream(bytes))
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

            QueueRefresh(video);

            var record = Result(ScanStatus.Downloaded, (wantForced ? "Forced: " : "Full: ") + best.Entry.Attributes.Release);
            record.SavedPath = savedPath;
            record.FileId = best.File.FileId;
            record.MatchReason = GetReason(best, timing);
            record.TimingChecked = SubtitleTiming.Fingerprint(bytes);
            downloaded.Add(new DownloadedSubtitle(
                video.Id,
                record.Name,
                wantForced,
                language,
                best.Entry.Attributes.MovieHashMatch == true,
                remaining));
            _activity.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Downloaded {0} {1} subtitle for {2} ({3}; {4}){5}",
                wantForced ? "forced" : "full",
                language,
                record.Name,
                best.Entry.Attributes.Release,
                record.MatchReason,
                remaining is int left ? $"; {left} downloads left today" : string.Empty));
            return record;
        }
        catch (DownloadQuotaExceededException ex)
        {
            _activity.Warning(ex.Message);
            return Result(ScanStatus.Error, "Quota reached, will retry next run");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _activity.Error("Failed for " + Record(video, ScanStatus.Error, string.Empty).Name, ex);
            return Result(ScanStatus.Error, ex.Message);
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

    private ScanRecord Record(Video video, ScanStatus status, string detail) => new()
    {
        Name = video is MediaBrowser.Controller.Entities.TV.Episode e
            ? $"{e.SeriesName} S{e.ParentIndexNumber:00}E{e.IndexNumber:00} - {e.Name}"
            : DescribeMovie(video, _inspector.GetMainVersion(video)),
        LastChecked = DateTime.UtcNow,
        Status = status,
        Detail = detail
    };

    // Other versions of a film are told apart by file name.
    private static string DescribeMovie(Video video, Video main)
        => $"{main.Name} ({main.ProductionYear})"
            + (ReferenceEquals(video, main) ? string.Empty : $" [{Path.GetFileNameWithoutExtension(video.Path)}]");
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
