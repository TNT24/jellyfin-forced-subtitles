using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ForcedSubtitles.Notifications;
using Jellyfin.Plugin.ForcedSubtitles.OpenSubtitles;
using Jellyfin.Plugin.ForcedSubtitles.Scanning;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ForcedSubtitles.Api;

/// <summary>
/// Endpoints used by the plugin's settings page.
/// </summary>
[ApiController]
[Route("ForcedSubtitles")]
[Authorize(Policy = "RequiresElevation")]
public class ForcedSubtitlesController : ControllerBase
{
    private readonly ScanStore _store;
    private readonly OpenSubtitlesClient _client;
    private readonly ForcedSubtitleProcessor _processor;
    private readonly ActivityLog _activity;

    /// <summary>
    /// Initializes a new instance of the <see cref="ForcedSubtitlesController"/> class.
    /// </summary>
    /// <param name="store">Scan state store.</param>
    /// <param name="client">OpenSubtitles client.</param>
    /// <param name="processor">Processor.</param>
    /// <param name="activity">Activity log.</param>
    public ForcedSubtitlesController(ScanStore store, OpenSubtitlesClient client, ForcedSubtitleProcessor processor, ActivityLog activity)
    {
        _store = store;
        _client = client;
        _processor = processor;
        _activity = activity;
    }

    /// <summary>Gets counts per status and the most recent non-trivial results.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="inspector">Subtitle inspector.</param>
    /// <param name="filter">"flagged", a <see cref="ScanStatus"/> name, or empty for everything of interest.</param>
    /// <param name="term">Part of the name, or empty.</param>
    /// <returns>The report.</returns>
    [HttpGet("Report")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetReport([FromServices] ILibraryManager libraryManager, [FromServices] SubtitleInspector inspector, [FromQuery] string? filter = null, [FromQuery] string? term = null)
    {
        var all = _store.Snapshot();
        var matching = Filter(all, filter, term);
        return new
        {
            Counts = all.GroupBy(r => r.Value.Status.ToString()).ToDictionary(g => g.Key, g => g.Count()),
            Flagged = all.Count(r => r.Value.Warning is not null),
            Total = matching.Count,

            // Downloads get their own share, so daily "none available" results don't push them (and their
            // "Wrong subtitle" button) off the list.
            Recent = matching
                .GroupBy(r => r.Value.Warning is not null ? 0 : r.Value.Status == ScanStatus.Downloaded ? 1 : 2)
                .SelectMany(g => g.OrderByDescending(r => r.Value.LastChecked).Take(200))
                .Select(r => (r.Key, r.Value, Files: GetExistingFiles(libraryManager, r.Key, r.Value)))
                .OrderByDescending(r => r.Value.Warning is not null)
                .ThenByDescending(r => r.Value.LastChecked)
                .Select(r => new
                {
                    ItemId = r.Key,
                    r.Value.Name,
                    Status = r.Value.Status.ToString(),
                    r.Value.Detail,
                    r.Value.MatchReason,
                    r.Value.Warning,
                    CanReject = (r.Value.Status == ScanStatus.Downloaded && r.Value.SavedPath is not null) || r.Files.Count > 0,

                    CanImprove = (r.Value.Status == ScanStatus.Downloaded && r.Value.SavedPath is not null) || r.Files.Count == 1,

                    // Not downloaded by this plugin, so the page asks before they are deleted.
                    ExistingFiles = r.Files,
                    Embedded = inspector.DescribeEmbedded(r.Key),
                    r.Value.LastChecked
                })
        };
    }

    private List<string> GetExistingFiles(ILibraryManager libraryManager, Guid itemId, ScanRecord record)
        => record.Status == ScanStatus.AlreadyHas && libraryManager.GetItemById(itemId) is Video video
            ? _processor.GetExistingFiles(video)
            : [];

    /// <summary>Picks the results to list.</summary>
    /// <param name="all">All records.</param>
    /// <param name="filter">"flagged", a status name, or empty for everything. Videos that needed nothing are then only included when searching by name.</param>
    /// <param name="term">Part of the name, or empty.</param>
    /// <returns>The matching records.</returns>
    internal static List<KeyValuePair<Guid, ScanRecord>> Filter(IEnumerable<KeyValuePair<Guid, ScanRecord>> all, string? filter, string? term)
    {
        var flagged = string.Equals(filter, "flagged", StringComparison.OrdinalIgnoreCase);
        ScanStatus? status = Enum.TryParse<ScanStatus>(filter, true, out var parsed) ? parsed : null;
        var text = term?.Trim() ?? string.Empty;
        return all
            .Where(r => flagged ? r.Value.Warning is not null
                : status is not null ? r.Value.Status == status
                : text.Length > 0 || r.Value.Status != ScanStatus.AlreadyHas || r.Value.Warning is not null)
            .Where(r => text.Length == 0 || r.Value.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Says where the API key and login are coming from (without revealing them), whether a check
    /// is running, and when downloads resume if the daily allowance is used up.
    /// </summary>
    /// <returns>Status.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetStatus()
    {
        var c = _client.Credentials;
        return new { c.ApiKeySource, c.LoginSource, c.Username, _processor.IsRunning, _client.DownloadsBlockedUntil };
    }

    /// <summary>Gets the plugin's activity log, newest first.</summary>
    /// <returns>Log entries.</returns>
    [HttpGet("Log")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetLog()
    {
        return _activity.Recent()
            .Select(e => new { e.Time, Level = e.Level.ToString(), e.Message })
            .ToList();
    }

    /// <summary>Clears the activity log.</summary>
    /// <returns>No content.</returns>
    [HttpPost("Log/Clear")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult ClearLog()
    {
        _activity.Clear();
        return NoContent();
    }

    /// <summary>Logs in to OpenSubtitles and reports the daily download allowance.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result of the test.</returns>
    [HttpPost("Test")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> Test(CancellationToken cancellationToken)
    {
        try
        {
            var info = await _client.GetUserInfoAsync(cancellationToken).ConfigureAwait(false);
            return new { Ok = true, Message = $"Connected as {_client.Credentials.Username} ({info.Level}). {info.RemainingDownloads} of {info.AllowedDownloads} downloads left today." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { Ok = false, ex.Message };
        }
    }

    /// <summary>Sends a test message to the Discord webhook in the saved settings.</summary>
    /// <param name="notifier">Discord notifications.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result of the test.</returns>
    [HttpPost("TestDiscord")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> TestDiscord([FromServices] SubtitleNotifier notifier, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.DiscordWebhookUrl))
        {
            return new { Ok = false, Message = "Enter a Discord webhook URL first." };
        }

        try
        {
            await notifier.TestAsync(cancellationToken).ConfigureAwait(false);
            return new { Ok = true, Message = "Sent. Check your Discord channel." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { Ok = false, ex.Message };
        }
    }

    /// <summary>Starts a full check in the background, unless there is a reason it can't do anything.</summary>
    /// <returns>Whether it started, and a message for the user.</returns>
    [HttpPost("Run")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Run()
    {
        if (!_client.IsConfigured)
        {
            return new { Started = false, Message = "No OpenSubtitles API key. Enter one under Advanced, then save." };
        }

        if (_processor.IsRunning)
        {
            return new { Started = false, Message = "A check is already running. Press Refresh to see its progress." };
        }

        if (_client.DownloadsBlockedUntil is DateTime until)
        {
            return new
            {
                Started = false,
                Message = $"The daily download limit is used up until {ForcedSubtitleProcessor.FormatUtc(until)}. The next run after that carries on.",
            };
        }

        _processor.RunInBackground(false);
        return new { Started = true, Message = "Check started in the background. Press Refresh in a minute to see results." };
    }

    /// <summary>Finds shows and movies by name, for the re-search box.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="term">Part of the name.</param>
    /// <returns>Up to 15 matches.</returns>
    [HttpGet("Find")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Find([FromServices] ILibraryManager libraryManager, [FromQuery] string? term)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Trim().Length < 2)
        {
            return Array.Empty<object>();
        }

        return libraryManager.GetItemList(new InternalItemsQuery
            {
                SearchTerm = term.Trim(),
                IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Movie],
                IsVirtualItem = false,
                Recursive = true,
                Limit = 15,
            })
            .Select(i => new
            {
                i.Id,
                i.Name,
                Year = i.ProductionYear,
                Type = i is Series ? "Show" : "Movie",
            })
            .ToList();
    }

    /// <summary>Lists a show's seasons, for the re-search box.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="seriesId">The show.</param>
    /// <returns>The seasons in order.</returns>
    [HttpGet("Seasons")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Seasons([FromServices] ILibraryManager libraryManager, [FromQuery] Guid seriesId)
    {
        if (libraryManager.GetItemById(seriesId) is not Series)
        {
            return Array.Empty<object>();
        }

        return libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Season],
                IsVirtualItem = false,
                AncestorIds = [seriesId],
                Recursive = true,
            })
            .OfType<Season>()
            .OrderBy(s => s.IndexNumber ?? int.MaxValue)
            .Select(s => new { s.Id, s.Name })
            .ToList();
    }

    /// <summary>
    /// Searches OpenSubtitles again for a show, season, movie or episode straight away, ignoring when it was last
    /// searched. Runs in the background, after any check that is already running.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="itemId">The show, season, movie or episode.</param>
    /// <returns>Whether it started, and a message for the user.</returns>
    [HttpPost("Research")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Research([FromServices] ILibraryManager libraryManager, [FromQuery] Guid itemId)
    {
        if (!_client.IsConfigured)
        {
            return new { Started = false, Message = "No OpenSubtitles API key. Enter one under Advanced, then save." };
        }

        if (_client.DownloadsBlockedUntil is DateTime until)
        {
            return new
            {
                Started = false,
                Message = $"The daily download limit is used up until {ForcedSubtitleProcessor.FormatUtc(until)}. Try again after that.",
            };
        }

        var item = libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return new { Started = false, Message = "That item isn't in Jellyfin any more." };
        }

        var videos = _processor.GetVideosFor(item);
        if (videos.Count == 0)
        {
            return new { Started = false, Message = $"{item.Name} has no video files to search for." };
        }

        var label = item switch
        {
            Season s => $"{s.SeriesName} {s.Name}",
            Episode e => $"{e.SeriesName} S{e.ParentIndexNumber:00}E{e.IndexNumber:00}",
            _ => item.Name
        };
        var queued = _processor.IsRunning ? " It will start when the check that is running now finishes." : string.Empty;
        _processor.ResearchInBackground(label, videos);
        return new
        {
            Started = true,
            Message = $"Searching again for {label} ({videos.Count} {(videos.Count == 1 ? "video" : "videos")}).{queued} Results appear below and in the log.",
        };
    }

    /// <summary>
    /// Looks for a better subtitle than the one a video has, in the background. The current one stays unless one is found.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="itemId">The movie or episode.</param>
    /// <returns>Whether it started, and a message for the user.</returns>
    [HttpPost("FindBetter")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> FindBetter([FromServices] ILibraryManager libraryManager, [FromQuery] Guid itemId)
    {
        if (!_client.IsConfigured)
        {
            return new { Started = false, Message = "No OpenSubtitles API key. Enter one under Advanced, then save." };
        }

        if (_client.DownloadsBlockedUntil is DateTime until)
        {
            return new
            {
                Started = false,
                Message = $"The daily download limit is used up until {ForcedSubtitleProcessor.FormatUtc(until)}. Try again after that.",
            };
        }

        if (libraryManager.GetItemById(itemId) is not Video video)
        {
            return new { Started = false, Message = "That item isn't in Jellyfin any more." };
        }

        var queued = _processor.IsRunning ? " It will start when the check that is running now finishes." : string.Empty;
        _processor.ResearchInBackground(video.Name, [video], true);
        return new
        {
            Started = true,
            Message = $"Looking for a better subtitle for {video.Name}.{queued} The current one stays unless a better one is found. The Log tab says what happened.",
        };
    }

    /// <summary>
    /// Deletes the downloaded or existing subtitle file of a video, remembers not to use it again, and looks for another.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="itemId">The movie or episode.</param>
    /// <returns>Whether it was removed, and a message for the user.</returns>
    [HttpPost("Reject")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Reject([FromServices] ILibraryManager libraryManager, [FromQuery] Guid itemId)
    {
        if (libraryManager.GetItemById(itemId) is not Video video)
        {
            return new { Ok = false, Message = "That item isn't in Jellyfin any more." };
        }

        try
        {
            if (!_processor.RejectSubtitle(video))
            {
                return new { Ok = false, Message = "There is no subtitle file to remove for that video. Subtitles inside the video file can't be removed." };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _activity.Error("Could not delete the subtitle for " + video.Name, ex);
            return new { Ok = false, Message = "Could not delete the subtitle: " + ex.Message };
        }

        if (_client.DownloadsBlockedUntil is DateTime until)
        {
            return new
            {
                Ok = true,
                Message = $"Subtitle removed. The daily download limit is used up until {ForcedSubtitleProcessor.FormatUtc(until)}; the next run after that looks for another.",
            };
        }

        _processor.ResearchInBackground(video.Name, [video]);
        return new { Ok = true, Message = "Subtitle removed. Looking for another one now; press Refresh in a minute to see the result." };
    }

    /// <summary>Checks existing subtitles against the current matching rules, in the background. Changes no files.</summary>
    /// <returns>Whether it started, and a message for the user.</returns>
    [HttpPost("Recheck")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Recheck()
    {
        if (!_client.IsConfigured)
        {
            return new { Started = false, Message = "No OpenSubtitles API key. Enter one under Advanced, then save." };
        }

        if (_processor.IsRunning)
        {
            return new { Started = false, Message = "A check is already running. Try again when it finishes." };
        }

        _processor.RecheckInBackground();
        return new { Started = true, Message = "Re-checking existing subtitles in the background. Any that may not fit appear at the top of the results; press Refresh to see them." };
    }

    /// <summary>Forgets scan history so every video is re-checked on the next run.</summary>
    /// <returns>No content.</returns>
    [HttpPost("Reset")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Reset()
    {
        _store.Clear();
        _activity.Info("History cleared; every video will be checked again on the next run");
        return NoContent();
    }
}
