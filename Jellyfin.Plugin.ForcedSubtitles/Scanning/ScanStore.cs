using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>Outcome of checking one video.</summary>
public enum ScanStatus
{
    /// <summary>The video already had the subtitles it needs.</summary>
    AlreadyHas,

    /// <summary>A subtitle was downloaded.</summary>
    Downloaded,

    /// <summary>OpenSubtitles had nothing suitable.</summary>
    NotFound,

    /// <summary>Something went wrong; retried next run.</summary>
    Error,

    /// <summary>The user said the downloaded subtitle doesn't fit; another is searched for on the next run.</summary>
    Rejected
}

/// <summary>Result of the last check of one video.</summary>
public sealed class ScanRecord
{
    /// <summary>Gets or sets the item name for display.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets when the item was last checked (UTC).</summary>
    public DateTime LastChecked { get; set; }

    /// <summary>Gets or sets the outcome.</summary>
    public ScanStatus Status { get; set; }

    /// <summary>Gets or sets a human readable detail.</summary>
    public string? Detail { get; set; }

    /// <summary>Gets or sets the subtitle file written, for <see cref="ScanStatus.Downloaded"/>.</summary>
    public string? SavedPath { get; set; }

    /// <summary>Gets or sets the OpenSubtitles file id downloaded, for <see cref="ScanStatus.Downloaded"/>.</summary>
    public int? FileId { get; set; }

    /// <summary>Gets or sets why the downloaded subtitle was expected to fit.</summary>
    public string? MatchReason { get; set; }

    /// <summary>Gets or sets why the subtitle may not fit, from the last re-check of existing subtitles.</summary>
    public string? Warning { get; set; }

    /// <summary>Gets or sets when a better subtitle was last looked for (UTC).</summary>
    public DateTime? UpgradeChecked { get; set; }

    /// <summary>Gets or sets the deleted subtitle file, for <see cref="ScanStatus.Rejected"/>. Jellyfin may still list it.</summary>
    public string? RemovedPath { get; set; }

    /// <summary>Gets or sets deleted subtitle files that didn't come from this plugin. Jellyfin may still list them.</summary>
    public string[] RemovedPaths { get; set; } = [];

    /// <summary>Gets or sets the fingerprint of the subtitle whose timing was last checked, so it is only checked once.</summary>
    public string? TimingChecked { get; set; }

    /// <summary>Gets or sets a value indicating whether the subtitle doesn't fit, and is kept only until another is found.</summary>
    public bool NeedsReplacement { get; set; }

    /// <summary>Gets or sets when a replacement was last searched for (UTC).</summary>
    public DateTime? ReplacementChecked { get; set; }

    /// <summary>Gets or sets OpenSubtitles file ids that were tried but not shown to be better than the current subtitle.</summary>
    public int[] TriedFileIds { get; set; } = [];

    /// <summary>Gets or sets the OpenSubtitles file ids that don't fit this video.</summary>
    public int[] RejectedFileIds { get; set; } = [];

    /// <summary>Gets or sets the releases that don't fit, for downloads from before file ids were remembered.</summary>
    public string[] RejectedReleases { get; set; } = [];

    /// <summary>Gets or sets the timing of subtitles that don't fit (see <see cref="SubtitleTiming.Fingerprint"/>).</summary>
    public string[] RejectedTimings { get; set; } = [];
}

/// <summary>
/// Remembers what has been checked so unchanged videos aren't searched again every run.
/// Persisted as JSON in the plugin's data folder.
/// </summary>
public sealed class ScanStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly ILogger<ScanStore> _logger;
    private Dictionary<Guid, ScanRecord>? _records;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScanStore"/> class.
    /// </summary>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public ScanStore(IApplicationPaths paths, ILogger<ScanStore> logger)
    {
        _path = Path.Combine(paths.PluginConfigurationsPath, "ForcedSubtitles", "scan-state.json");
        _logger = logger;
    }

    /// <summary>Gets the record for an item.</summary>
    /// <param name="itemId">Item id.</param>
    /// <returns>The record, or null if never checked.</returns>
    public ScanRecord? Get(Guid itemId)
    {
        lock (_lock)
        {
            return Load().GetValueOrDefault(itemId);
        }
    }

    /// <summary>
    /// Stores a record (call <see cref="Save"/> to persist). Subtitles already rejected for the item stay rejected.
    /// </summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="record">The record.</param>
    public void Set(Guid itemId, ScanRecord record)
    {
        lock (_lock)
        {
            var records = Load();
            if (records.TryGetValue(itemId, out var old))
            {
                record.RejectedFileIds = old.RejectedFileIds.Union(record.RejectedFileIds).ToArray();
                record.RejectedReleases = old.RejectedReleases.Union(record.RejectedReleases).ToArray();
                record.RejectedTimings = old.RejectedTimings.Union(record.RejectedTimings).ToArray();
            }

            records[itemId] = record;
        }
    }

    /// <summary>Marks the subtitle downloaded for an item as not fitting, so it isn't picked again, and saves.</summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="downloaded">The record of the download.</param>
    /// <param name="timing">The subtitle's <see cref="SubtitleTiming.Fingerprint"/>, if the file could be read.</param>
    public void Reject(Guid itemId, ScanRecord downloaded, string? timing = null)
    {
        var release = GetRelease(downloaded);
        lock (_lock)
        {
            Set(itemId, new ScanRecord
            {
                Name = downloaded.Name,
                LastChecked = DateTime.UtcNow,
                Status = ScanStatus.Rejected,
                Detail = "Didn't fit; will look for another. " + downloaded.Detail,
                RemovedPath = downloaded.SavedPath,
                RejectedFileIds = downloaded.FileId is int id ? [id] : [],
                RejectedReleases = downloaded.FileId is null && !string.IsNullOrWhiteSpace(release) ? [release] : [],
                RejectedTimings = timing is null ? [] : [timing],
            });
            Save();
        }
    }

    /// <summary>Marks subtitle files that didn't come from this plugin as not fitting, and saves.</summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="name">The item's name for display.</param>
    /// <param name="paths">The deleted files.</param>
    /// <param name="timings">Their fingerprints.</param>
    public void RejectExisting(Guid itemId, string name, string[] paths, string[] timings)
    {
        lock (_lock)
        {
            Set(itemId, new ScanRecord
            {
                Name = name,
                LastChecked = DateTime.UtcNow,
                Status = ScanStatus.Rejected,
                Detail = "Didn't fit; will look for another. Removed (copy kept) " + string.Join(", ", paths.Select(Path.GetFileName)),
                RemovedPaths = paths,
                RejectedTimings = timings,
            });
            Save();
        }
    }

    /// <summary>Changes a record, unless it has been replaced since it was read.</summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="record">The record from <see cref="Get"/>.</param>
    /// <param name="change">Makes the change.</param>
    public void Update(Guid itemId, ScanRecord record, Action<ScanRecord> change)
    {
        lock (_lock)
        {
            if (ReferenceEquals(Load().GetValueOrDefault(itemId), record))
            {
                change(record);
            }
        }
    }

    /// <summary>Gets the release name of a downloaded subtitle.</summary>
    /// <param name="downloaded">The record, whose detail is "Forced: release" or "Full: release".</param>
    /// <returns>The release, if known.</returns>
    internal static string? GetRelease(ScanRecord downloaded)
        => downloaded.Detail?.Split(": ", 2) is [_, var release] ? release : null;

    /// <summary>Returns a snapshot of all records.</summary>
    /// <returns>All records.</returns>
    public List<KeyValuePair<Guid, ScanRecord>> Snapshot()
    {
        lock (_lock)
        {
            return Load().ToList();
        }
    }

    /// <summary>Removes records whose item no longer exists.</summary>
    /// <param name="exists">Returns whether an item id still exists. Called without holding the store's lock.</param>
    /// <returns>How many records were removed.</returns>
    public int RemoveWhereMissing(Func<Guid, bool> exists)
    {
        List<Guid> ids;
        lock (_lock)
        {
            ids = Load().Keys.ToList();
        }

        // Looking items up can be slow, so other callers aren't held up meanwhile.
        var gone = ids.Where(id => !exists(id)).ToList();
        lock (_lock)
        {
            var records = Load();
            return gone.Count(records.Remove);
        }
    }

    /// <summary>Removes every record whose item id isn't in a set.</summary>
    /// <param name="keep">The ids to keep.</param>
    /// <returns>How many records were removed.</returns>
    public int RemoveAllExcept(IReadOnlySet<Guid> keep)
    {
        lock (_lock)
        {
            var records = Load();
            var gone = records.Keys.Where(id => !keep.Contains(id)).ToList();
            foreach (var id in gone)
            {
                records.Remove(id);
            }

            return gone.Count;
        }
    }

    /// <summary>Forgets everything so the next run re-checks every video.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _records = [];
            Save();
        }
    }

    /// <summary>Writes the records to disk.</summary>
    public void Save()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Load(), JsonOptions));
                File.Move(tmp, _path, true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save forced subtitle scan state to {Path}", _path);
            }
        }
    }

    private Dictionary<Guid, ScanRecord> Load()
    {
        if (_records is not null)
        {
            return _records;
        }

        try
        {
            if (File.Exists(_path))
            {
                _records = JsonSerializer.Deserialize<Dictionary<Guid, ScanRecord>>(File.ReadAllText(_path), JsonOptions);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ignoring unreadable scan state at {Path}", _path);
        }

        return _records ??= [];
    }
}
