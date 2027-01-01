using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>
/// Checks a subtitle's timing against the subtitle tracks inside the video, which are in sync with it.
/// </summary>
public sealed class TimingChecker
{
    // A few languages are enough: a full track in the film's own language may leave out the foreign lines.
    private const int MaxTracks = 4;

    private readonly ISubtitleEncoder _encoder;
    private readonly SubtitleInspector _inspector;
    private readonly ActivityLog _activity;

    /// <summary>
    /// Initializes a new instance of the <see cref="TimingChecker"/> class.
    /// </summary>
    /// <param name="encoder">Reads tracks from videos.</param>
    /// <param name="inspector">Subtitle inspector.</param>
    /// <param name="activity">Activity log.</param>
    public TimingChecker(ISubtitleEncoder encoder, SubtitleInspector inspector, ActivityLog activity)
    {
        _encoder = encoder;
        _inspector = inspector;
        _activity = activity;
    }

    /// <summary>Whether a video has a track to compare with. Doesn't read the file.</summary>
    /// <param name="video">The video.</param>
    /// <param name="language">The wanted language.</param>
    /// <returns>True if it has.</returns>
    public bool CanCheck(Video video, string language) => _inspector.GetTimingTracks(video, language).Count > 0;

    /// <summary>
    /// Reads the tracks to compare with. Jellyfin reads through the whole video for this the first time, and
    /// keeps the result.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <param name="language">The wanted language.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>When lines start, per track. Empty if nothing could be read.</returns>
    public async Task<IReadOnlyList<List<double>>> ReadTracksAsync(Video video, string language, CancellationToken cancellationToken)
    {
        var tracks = new List<List<double>>();
        foreach (var stream in _inspector.GetTimingTracks(video, language))
        {
            if (tracks.Count >= MaxTracks)
            {
                break;
            }

            try
            {
                // Picture subtitles can't be converted, but are returned as they are when asked for in their own format.
                var content = await _encoder.GetSubtitles(
                    video,
                    video.Id.ToString("N", CultureInfo.InvariantCulture),
                    stream.Index,
                    stream.IsTextSubtitleStream ? "srt" : stream.Codec,
                    0,
                    0,
                    true,
                    cancellationToken).ConfigureAwait(false);
                using var copy = new MemoryStream();
                await using (content.ConfigureAwait(false))
                {
                    await content.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                }

                var starts = stream.IsTextSubtitleStream ? SubtitleTiming.ReadStarts(copy.ToArray()) : TimingMatcher.ReadPgs(copy.ToArray());
                if (starts.Count > 0)
                {
                    tracks.Add(starts);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // All tracks are read in one go, so the others would fail too.
                _activity.Warning($"Could not read the subtitle tracks in {video.Name} to check timing: {ex.Message}");
                break;
            }
        }

        return tracks;
    }

    /// <summary>Compares a subtitle with the tracks.</summary>
    /// <param name="srt">The subtitle file.</param>
    /// <param name="tracks">From <see cref="ReadTracksAsync"/>.</param>
    /// <returns>The clearest result: one track that shows it is in sync is enough.</returns>
    internal static TimingResult Check(byte[] srt, IReadOnlyList<List<double>> tracks)
    {
        var starts = SubtitleTiming.ReadStarts(srt);
        TimingResult result = default;
        foreach (var track in tracks)
        {
            var r = TimingMatcher.Compare(starts, track);
            if (r.Verdict == TimingVerdict.Good)
            {
                return r;
            }

            if (result.Verdict == TimingVerdict.Unknown || (result.Verdict == TimingVerdict.Bad && r.Verdict == TimingVerdict.Fixable))
            {
                result = r;
            }
        }

        return result;
    }

    /// <summary>Describes a correction, for the log.</summary>
    /// <param name="r">The result.</param>
    /// <returns>For example "moved 2.4 s later".</returns>
    internal static string Describe(TimingResult r)
    {
        var speed = r.Scale == 1 ? string.Empty : "speed corrected";
        var move = Math.Abs(r.Offset) < 0.05
            ? string.Empty
            : string.Format(CultureInfo.InvariantCulture, "moved {0:0.0} s {1}", Math.Abs(r.Offset), r.Offset > 0 ? "later" : "earlier");
        return speed.Length > 0 && move.Length > 0 ? speed + " and " + move : speed + move;
    }
}
