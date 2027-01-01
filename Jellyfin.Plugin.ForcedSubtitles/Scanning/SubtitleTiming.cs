using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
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

    private static readonly Regex CueTimes = new(
        @"^\s*(\d{1,3}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,3}):(\d{2}):(\d{2})[,.](\d{1,3})",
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

    /// <summary>Reads when each line starts.</summary>
    /// <param name="srt">The subtitle file.</param>
    /// <returns>Times in seconds.</returns>
    public static List<double> ReadStarts(byte[] srt)
        => CueTimes.Matches(Encoding.Latin1.GetString(srt)).Select(m => Seconds(m, 1)).ToList();

    /// <summary>Moves every line to time * scale + offset. Nothing but the times changes, whatever the text encoding.</summary>
    /// <param name="srt">The subtitle file.</param>
    /// <param name="scale">Speed correction.</param>
    /// <param name="offset">Seconds to add.</param>
    /// <returns>The corrected file.</returns>
    public static byte[] Retime(byte[] srt, double scale, double offset)
    {
        // Latin-1 maps every byte to a character and back, so the text survives unread.
        string Move(Match m, int group)
        {
            var ms = Math.Max(0, (long)Math.Round(((Seconds(m, group) * scale) + offset) * 1000));
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}", ms / 3600000, ms / 60000 % 60, ms / 1000 % 60, ms % 1000);
        }

        return Encoding.Latin1.GetBytes(CueTimes.Replace(
            Encoding.Latin1.GetString(srt),
            m => m.Value[..(m.Groups[1].Index - m.Index)] + Move(m, 1) + " --> " + Move(m, 5)));
    }

    private static double Seconds(Match m, int group)
    {
        int N(int i) => int.Parse(m.Groups[group + i].Value, CultureInfo.InvariantCulture);
        return (N(0) * 3600) + (N(1) * 60) + N(2) + (N(3) / Math.Pow(10, m.Groups[group + 3].Length));
    }

    /// <summary>
    /// Identifies a subtitle by its timing, so one the user rejected is recognised when it is downloaded again,
    /// even under another name or with another text encoding.
    /// </summary>
    /// <param name="file">The subtitle file.</param>
    /// <returns>The same text for files with the same timing.</returns>
    public static string Fingerprint(byte[] file)
    {
        var times = string.Join('\n', CueTimes.Matches(Encoding.UTF8.GetString(file))
            .Select(m => string.Join(':', m.Groups.Cast<Group>().Skip(1).Select(g => g.Value))));
        return Convert.ToHexString(SHA256.HashData(times.Length > 0 ? Encoding.ASCII.GetBytes(times) : file));
    }
}
