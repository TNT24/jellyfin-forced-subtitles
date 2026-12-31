using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.ForcedSubtitles.Scanning;

/// <summary>
/// What a release or file name says about where a video came from. The title and year are left out, because
/// every subtitle for the same film shares them.
/// </summary>
internal sealed class ReleaseInfo
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // Different spellings of the same thing, e.g. "Blu-Ray" and "BluRay". WEB-DL and WEBRip have the same timing.
    private static readonly (Regex Pattern, string Replacement)[] Spellings =
    [
        (new Regex(@"[\[{(](?:tmdb|imdb|tvdb)(?:id)?[-=][^\]})]*[\]})]", Options), " "),
        (new Regex(@"['’`]", Options), string.Empty),
        (new Regex(@"(?<![a-z0-9])blu[ ._-]?ray", Options), "bluray"),
        (new Regex(@"(?<![a-z0-9])b[dr][ ._-]?(?:rip|remux|disk)(?![a-z0-9])", Options), "bluray"),
        (new Regex(@"(?<![a-z0-9])web[ ._-]?(?:dl[ ._-]?rip|dl|rip|hd)(?![a-z0-9])", Options), "web"),
        (new Regex(@"(?<![a-z0-9])dvd[ ._-]?(?:rip|r|5|9)(?![a-z0-9])", Options), "dvd"),
        (new Regex(@"(?<![a-z0-9])hd[ ._-]?tv(?:[ ._-]?rip)?(?![a-z0-9])", Options), "hdtv"),
        (new Regex(@"(?<![a-z0-9])(?:[hx][ ._]?264|avc)(?![a-z0-9])", Options), "x264"),
        (new Regex(@"(?<![a-z0-9])(?:[hx][ ._]?265|hevc)(?![a-z0-9])", Options), "x265"),
    ];

    private static readonly Dictionary<string, string> SourceNames = new(StringComparer.Ordinal)
    {
        ["bluray"] = "BluRay",
        ["web"] = "WEB",
        ["dvd"] = "DVD",
        ["hdtv"] = "TV",
        ["pdtv"] = "TV",
        ["tvrip"] = "TV",
        ["dvdscr"] = "Screener",
        ["screener"] = "Screener",
        ["hdcam"] = "Cinema",
        ["camrip"] = "Cinema",
        ["hdts"] = "Cinema",
        ["telesync"] = "Cinema",
        ["telecine"] = "Cinema",
    };

    // Could just as well be part of a title, so they only count after the year or episode number.
    private static readonly Dictionary<string, string> ShortSourceNames = new(StringComparer.Ordinal)
    {
        ["bd"] = "BluRay",
        ["amzn"] = "WEB",
        ["nf"] = "WEB",
        ["dsnp"] = "WEB",
        ["hmax"] = "WEB",
        ["atvp"] = "WEB",
        ["cam"] = "Cinema",
        ["ts"] = "Cinema",
        ["tc"] = "Cinema",
    };

    // Matched against the tags joined by single spaces.
    private static readonly (Regex Pattern, string Name)[] EditionNames =
    [
        (new Regex(@"\bextended\b", Options), "Extended"),
        (new Regex(@"\bdirectors? (?:cut|edition)\b|\bdc\b", Options), "Director's cut"),
        (new Regex(@"\b(?:unrated|uncut)\b", Options), "Unrated"),
        (new Regex(@"\btheatrical\b", Options), Theatrical),
        (new Regex(@"\bfinal cut\b", Options), "Final cut"),
        (new Regex(@"\bultimate (?:cut|edition)\b", Options), "Ultimate"),
        (new Regex(@"\bspecial edition\b", Options), "Special edition"),
        (new Regex(@"\bredux\b", Options), "Redux"),
    ];

    private static readonly Regex Words = new(@"[\p{L}\p{N}]+", Options);
    private static readonly Regex EpisodeNumber = new(@"^(?:s\d{1,4}(?:e\d{1,4})*|\d{1,2}x\d{2,3})$", Options);
    private static readonly Regex GroupAtEnd = new(@"(?<=[^\s-])-([\p{L}\p{N}]{2,})\s*(?:\[[^\]]*\])?\s*$", Options);
    private static readonly Regex NotAGroup = new(@"^(?:\d+[pi]?|x26[45]|dts|aac|ac3|hdr|atmos)$", Options);

    private ReleaseInfo(HashSet<string> sources, HashSet<string> editions, HashSet<string> tags, string? group, bool isRelease)
    {
        Sources = sources;
        Editions = editions;
        Tags = tags;
        Group = group;
        IsRelease = isRelease;
    }

    internal const string Theatrical = "Theatrical";

    /// <summary>Gets where it was ripped from (e.g. "BluRay"). Several when a subtitle lists several releases.</summary>
    public IReadOnlySet<string> Sources { get; }

    /// <summary>Gets the cuts it names (e.g. "Extended").</summary>
    public IReadOnlySet<string> Editions { get; }

    /// <summary>Gets every word that isn't part of the title.</summary>
    public IReadOnlySet<string> Tags { get; }

    /// <summary>Gets the release group, lowercase.</summary>
    public string? Group { get; }

    /// <summary>Gets a value indicating whether the name has a year or episode number, so is about one title.</summary>
    public bool IsRelease { get; }

    /// <summary>Adds what another name for the same video says.</summary>
    /// <param name="other">The other name, whose release group is used if this one has none.</param>
    /// <returns>Both combined.</returns>
    public ReleaseInfo With(ReleaseInfo other)
        => new([.. Sources, .. other.Sources], [.. Editions, .. other.Editions], [.. Tags, .. other.Tags], Group ?? other.Group, IsRelease || other.IsRelease);

    /// <summary>Reads a release or file name (without extension).</summary>
    /// <param name="name">The name.</param>
    /// <param name="titles">The film's title, or the show's and episode's.</param>
    /// <param name="year">The year, if known.</param>
    /// <returns>What it says.</returns>
    public static ReleaseInfo Parse(string? name, IEnumerable<string?> titles, int? year)
    {
        var text = Normalize(name);
        var words = Split(text);
        foreach (var title in titles)
        {
            RemoveSequence(words, Split(Normalize(title)));
        }

        // The tags come after the episode number or year.
        var start = words.FindIndex(EpisodeNumber.IsMatch);
        if (start < 0 && year is int y)
        {
            start = words.FindIndex(w => ParseYear(w) is int found && Math.Abs(found - y) <= 1);
        }

        if (start < 0)
        {
            start = words.FindLastIndex(w => ParseYear(w) is not null);
        }

        var hasStart = start >= 0;
        var tags = words.Skip(start + 1).ToList();

        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            if (SourceNames.TryGetValue(tag, out var source) || (hasStart && ShortSourceNames.TryGetValue(tag, out source)))
            {
                sources.Add(source);
            }
        }

        var joined = string.Join(' ', tags);
        var editions = EditionNames.Where(e => e.Pattern.IsMatch(joined)).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);

        string? group = null;
        var match = GroupAtEnd.Match(text);
        if (hasStart && match.Success)
        {
            var g = match.Groups[1].Value;
            if (tags.Contains(g) && !NotAGroup.IsMatch(g) && !SourceNames.ContainsKey(g) && !EditionNames.Any(e => e.Pattern.IsMatch(g)))
            {
                group = g;
            }
        }

        return new ReleaseInfo(sources, editions, tags.Where(t => t.Length > 1 && ParseYear(t) is null).ToHashSet(StringComparer.Ordinal), group, hasStart);
    }

    private static string Normalize(string? text)
    {
        var result = (text ?? string.Empty).ToLowerInvariant();
        foreach (var (pattern, replacement) in Spellings)
        {
            result = pattern.Replace(result, replacement);
        }

        return result;
    }

    private static List<string> Split(string text) => Words.Matches(text).Select(m => m.Value).ToList();

    private static int? ParseYear(string word)
        => word.Length == 4 && int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y is >= 1900 and < 2040 ? y : null;

    private static void RemoveSequence(List<string> words, List<string> sequence)
    {
        if (sequence.Count == 0)
        {
            return;
        }

        for (int i = 0; i + sequence.Count <= words.Count;)
        {
            if (words.Skip(i).Take(sequence.Count).SequenceEqual(sequence))
            {
                words.RemoveRange(i, sequence.Count);
            }
            else
            {
                i++;
            }
        }
    }
}
