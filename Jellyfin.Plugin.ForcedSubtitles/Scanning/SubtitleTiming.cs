using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>
/// Checks a downloaded subtitle's timing against the video's length.
/// </summary>
internal static class SubtitleTiming
{
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    private static readonly Regex Cue = new(
        @"^\s*(\d{1,3}):(\d{2}):(\d{2})[,.]\d{1,3}\s*-->",
        RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Whether the subtitle carries on after the video has ended, so was made for a longer cut or a slower
    /// version. A single late line is allowed, as some subtitles end with an advert at an arbitrary time.
    /// </summary>
    /// <param name="srt">The subtitle file.</param>
    /// <param name="runtime">The video's length, if known.</param>
    /// <returns>True if it can't fit.</returns>
    public static bool RunsPastEnd(byte[] srt, TimeSpan? runtime)
    {
        if (runtime is not TimeSpan length || length <= TimeSpan.Zero)
        {
            return false;
        }

        int late = 0;
        foreach (Match m in Cue.Matches(Encoding.UTF8.GetString(srt)))
        {
            static int N(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);
            var start = new TimeSpan(N(m.Groups[1]), N(m.Groups[2]), N(m.Groups[3]));
            if (start > length + Slack && ++late >= 2)
            {
                return true;
            }
        }

        return false;
    }
}
