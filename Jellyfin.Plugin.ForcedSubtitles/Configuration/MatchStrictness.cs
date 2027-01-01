namespace Jellyfin.Plugin.ForcedSubtitles.Configuration;

/// <summary>How sure the plugin must be that a subtitle fits the video, when there is no exact file-hash match.</summary>
public enum MatchStrictness
{
    /// <summary>
    /// No conflicts, and the same source or release group. The same frame rate is only enough when the timing can
    /// be checked against a track inside the video.
    /// </summary>
    Balanced,

    /// <summary>No conflicts, and the same source or release group.</summary>
    Strict,

    /// <summary>Take the best available, however poor.</summary>
    Loose
}
