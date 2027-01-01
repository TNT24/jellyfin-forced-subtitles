using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>What comparing a subtitle with a track inside the video showed.</summary>
public enum TimingVerdict
{
    /// <summary>Not enough in common to tell.</summary>
    Unknown,

    /// <summary>It lines up.</summary>
    Good,

    /// <summary>It lines up once it is moved, or sped up or slowed down.</summary>
    Fixable,

    /// <summary>Parts of it are off by different amounts, so it was made for a different cut.</summary>
    Bad
}

/// <summary>The result of a comparison. A time t in the subtitle belongs at t * Scale + Offset.</summary>
/// <param name="Verdict">The verdict.</param>
/// <param name="Scale">Speed correction.</param>
/// <param name="Offset">Seconds to add.</param>
public readonly record struct TimingResult(TimingVerdict Verdict, double Scale = 1, double Offset = 0);

/// <summary>
/// Compares when lines start in a subtitle with when they start in a track that is known to be in sync.
/// A forced subtitle has few lines and the track has many, so some always coincide by chance: a match only counts
/// when it is far better than that. Lines that match nothing prove nothing, because full tracks often leave out
/// the foreign lines.
/// </summary>
internal static class TimingMatcher
{
    private const double Tolerance = 0.35;
    private const double MaxOffset = 120;
    private const double Step = 0.1;

    // Smaller differences are normal between two subtitles of the same film.
    private const double InSync = 0.6;
    private const double MinShare = 0.6;
    private const double MaxChance = 0.001;

    // With fewer lines in place than this, one half may be right and the other not.
    private const double ClearShare = 0.85;

    // As it is, and PAL speed-up (24 or 23.976 to 25 fps) undone or applied.
    private static readonly double[] Scales = [1, 25 / (24000 / 1001.0), (24000 / 1001.0) / 25, 25 / 24.0, 24 / 25.0];

    /// <summary>Compares a subtitle with a track.</summary>
    /// <param name="subtitle">Start times in seconds.</param>
    /// <param name="reference">The track's start times in seconds.</param>
    /// <returns>The result.</returns>
    public static TimingResult Compare(IReadOnlyCollection<double> subtitle, IReadOnlyCollection<double> reference)
    {
        var sub = subtitle.Distinct().Order().ToArray();
        var track = reference.Distinct().Order().ToArray();
        if (sub.Length < 3 || track.Length < 3)
        {
            return default;
        }

        var inPlace = Search(sub, track, 1, InSync);
        if (inPlace.IsConvincing)
        {
            return new TimingResult(inPlace.Hits < ClearShare * sub.Length && HalvesDiffer(sub, track, 1) ? TimingVerdict.Bad : TimingVerdict.Good);
        }

        var best = Scales.Select(s => Search(sub, track, s, MaxOffset)).MaxBy(f => f.Hits);
        if (best.IsConvincing)
        {
            if (best.Hits < ClearShare * sub.Length && HalvesDiffer(sub, track, best.Scale))
            {
                return new TimingResult(TimingVerdict.Bad);
            }

            return best.Scale == 1 && Math.Abs(best.Offset) <= InSync
                ? new TimingResult(TimingVerdict.Good)
                : new TimingResult(TimingVerdict.Fixable, best.Scale, best.Offset);
        }

        return HalvesDiffer(sub, track, 1) ? new TimingResult(TimingVerdict.Bad) : default;
    }

    // Each half fits, but differently: something was cut or added in between.
    private static bool HalvesDiffer(double[] sub, double[] track, double scale)
    {
        var half = sub.Length / 2;
        var first = Search(sub[..half], track, scale, MaxOffset);
        var second = Search(sub[half..], track, scale, MaxOffset);
        return first.IsConvincing && second.IsConvincing && Math.Abs(first.Offset - second.Offset) > 1;
    }

    /// <summary>Reads when pictures appear in a PGS (BluRay) subtitle track.</summary>
    /// <param name="sup">The .sup data.</param>
    /// <returns>Start times in seconds.</returns>
    public static List<double> ReadPgs(ReadOnlySpan<byte> sup)
    {
        var starts = new List<double>();
        var showing = false;

        // Each segment: "PG", presentation time, decoding time, type, size. Times are in 1/90000 s.
        while (sup.Length >= 13 && sup[0] == 'P' && sup[1] == 'G')
        {
            var time = BinaryPrimitives.ReadUInt32BigEndian(sup[2..]) / 90000.0;
            var size = BinaryPrimitives.ReadUInt16BigEndian(sup[11..]);
            if (sup.Length < 13 + size)
            {
                break;
            }

            // 0x16 describes the screen: byte 7 is 0x80 for a new picture, byte 10 how many there are (0 clears it).
            if (sup[10] == 0x16 && size >= 11)
            {
                var visible = sup[13 + 10] > 0;
                if (visible && (!showing || sup[13 + 7] == 0x80))
                {
                    starts.Add(time);
                }

                showing = visible;
            }

            sup = sup[(13 + size)..];
        }

        return starts;
    }

    private static Fit Search(double[] sub, double[] track, double scale, double maxOffset)
    {
        var steps = (int)Math.Round(maxOffset / Step);
        int bestHits = -1, sumHits = 0;
        double bestOffset = 0;
        for (int i = -steps; i <= steps; i++)
        {
            var offset = i * Step;
            var hits = sub.Count(t => Distance(track, (t * scale) + offset) is double d && Math.Abs(d) <= Tolerance);
            sumHits += hits;
            if (hits > bestHits || (hits == bestHits && Math.Abs(offset) < Math.Abs(bestOffset)))
            {
                bestHits = hits;
                bestOffset = offset;
            }
        }

        // How often a line coincides by chance: measured away from the best place when searching widely, otherwise
        // over the same wide range. Raised a little, as dialogue comes in clusters.
        var chance = maxOffset > 10
            ? (double)sumHits / ((2 * steps) + 1) / sub.Length
            : Background(sub, track, scale);
        chance = Math.Clamp(chance * 1.3, 0.01, 1);

        // The middle of what is left over, for a more exact offset than the steps give.
        var left = sub.Select(t => Distance(track, (t * scale) + bestOffset)).Where(d => Math.Abs(d) <= Tolerance).Order().ToArray();
        if (left.Length > 0)
        {
            bestOffset += left[left.Length / 2];
        }

        var tries = Math.Max(1, 2 * maxOffset / (2 * Tolerance)) * (maxOffset > 10 ? Scales.Length : 1);
        var convincing = bestHits >= 3 && bestHits >= MinShare * sub.Length && Tail(sub.Length, bestHits, chance) * tries < MaxChance;
        return new Fit(scale, bestOffset, bestHits, convincing);
    }

    private static double Background(double[] sub, double[] track, double scale)
    {
        int hits = 0, n = 0;
        for (double offset = -60; offset <= 60; offset += 0.5)
        {
            hits += sub.Count(t => Math.Abs(Distance(track, (t * scale) + offset)) <= Tolerance);
            n += sub.Length;
        }

        return (double)hits / n;
    }

    // How far the nearest line of the track is (positive when it is later).
    private static double Distance(double[] track, double time)
    {
        var i = Array.BinarySearch(track, time);
        if (i >= 0)
        {
            return 0;
        }

        i = ~i;
        var after = i < track.Length ? track[i] - time : double.PositiveInfinity;
        var before = i > 0 ? track[i - 1] - time : double.NegativeInfinity;
        return after < -before ? after : before;
    }

    // The probability of at least this many hits by chance.
    private static double Tail(int n, int hits, double p)
    {
        if (p >= 1)
        {
            return 1;
        }

        double logTerm = n * Math.Log(1 - p), sum = hits == 0 ? Math.Exp(logTerm) : 0;
        for (int k = 1; k <= n; k++)
        {
            logTerm += Math.Log((double)(n - k + 1) / k) + Math.Log(p / (1 - p));
            sum += k >= hits ? Math.Exp(logTerm) : 0;
        }

        return sum;
    }

    private readonly record struct Fit(double Scale, double Offset, int Hits, bool IsConvincing);
}
