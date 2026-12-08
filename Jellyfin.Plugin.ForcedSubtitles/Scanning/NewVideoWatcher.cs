using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>
/// Checks new videos soon after Jellyfin adds them. Library post-scan tasks only run after a full library scan,
/// so without this, videos added by real-time monitoring or a Sonarr/Radarr import waited for the next full scan
/// or the daily run.
/// </summary>
/// <remarks>
/// Runs inside Jellyfin's startup, so nothing here may throw: every failure is logged and skipped.
/// </remarks>
public sealed class NewVideoWatcher : IHostedService, IDisposable
{
    // Wait for things to go quiet, so a season pack or a full library scan triggers one run, not hundreds.
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(2);

    // Jellyfin reads a new file's audio and subtitle tracks shortly after adding it. Videos it hadn't got to yet
    // are tried again this often, a limited number of times; the daily run catches anything left over.
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);
    private const int MaxRetries = 6;

    private readonly ILibraryManager _libraryManager;
    private readonly ForcedSubtitleProcessor _processor;
    private readonly ILogger<NewVideoWatcher> _logger;
    private readonly object _lock = new();
    private readonly HashSet<Guid> _pending = [];
    private readonly Timer _timer;
    private int _retries;
    private bool _running;

    /// <summary>
    /// Initializes a new instance of the <see cref="NewVideoWatcher"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="processor">The processor.</param>
    /// <param name="logger">Logger.</param>
    public NewVideoWatcher(ILibraryManager libraryManager, ForcedSubtitleProcessor processor, ILogger<NewVideoWatcher> logger)
    {
        _libraryManager = libraryManager;
        _processor = processor;
        _logger = logger;
        _timer = new Timer(_ => _ = OnTimerAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _libraryManager.ItemAdded += OnItemAdded;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Forced Subtitles: could not start watching for new videos");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _libraryManager.ItemAdded -= OnItemAdded;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Forced Subtitles: error stopping the new video watcher");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => _timer.Dispose();

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            if (Plugin.Instance?.Configuration.CheckOnLibraryScan != true
                || e.Item is not (Movie or Episode)
                || e.Item.IsVirtualItem)
            {
                return;
            }

            lock (_lock)
            {
                _pending.Add(e.Item.Id);
                _retries = 0;

                // A run in progress reschedules itself when it finishes and sees the new video.
                if (!_running)
                {
                    _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Forced Subtitles: could not queue a new video for checking");
        }
    }

    private async Task OnTimerAsync()
    {
        HashSet<Guid> batch;
        lock (_lock)
        {
            if (_running || _pending.Count == 0)
            {
                return;
            }

            _running = true;
            batch = [.. _pending];
        }

        TimeSpan? next = null;
        try
        {
            var result = await _processor.RunAsync(true, new Progress<double>(), CancellationToken.None).ConfigureAwait(false);
            lock (_lock)
            {
                // Done with everything in the batch, unless Jellyfin hadn't read its tracks yet or another check
                // was running. Videos added while this ran stay pending either way.
                if (!result.Ran && !result.WasBusy)
                {
                    // No login or out of downloads: retrying soon would only repeat that in the log. The daily run,
                    // or the check that starts when downloads renew, picks these videos up.
                    _pending.ExceptWith(batch);
                }
                else if (!result.WasBusy)
                {
                    _pending.RemoveWhere(id => batch.Contains(id) && !result.NotAnalyzed.Contains(id));
                }

                if (_pending.Count > 0)
                {
                    if (_pending.Any(id => !batch.Contains(id)))
                    {
                        _retries = 0;
                        next = QuietPeriod;
                    }
                    else if (_retries < MaxRetries)
                    {
                        _retries++;
                        next = RetryAfter;
                    }
                    else
                    {
                        // Leave them to the daily run.
                        _pending.Clear();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Forced Subtitles: checking new videos failed");
            lock (_lock)
            {
                _pending.Clear();
            }
        }
        finally
        {
            lock (_lock)
            {
                _running = false;
                if (next is TimeSpan wait)
                {
                    _timer.Change(wait, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }
}
