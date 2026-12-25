using System.Text.RegularExpressions;

namespace LyricsStatus.Services;

public sealed record SongCandidate(string Id, string Title, IReadOnlyList<string> Artists, string Album, int DurationMs, string? CoverUrl = null);

// Picks which search result is the song Windows says is playing.
public static partial class SongMatch
{
    // Windows reports some songs about a second shorter than Spotify does.
    const int CloseMs = 2500;

    public static SongCandidate? Best(LocalTrack local, IEnumerable<SongCandidate> candidates) => candidates
        .Where(c => SameArtist(local, c) && IsClose(local, c) && (local.DurationMs > 0 || SameSong(c, local)))
        .OrderByDescending(c => (Same(c.Title, local.Title) ? 4 : SameSong(c, local) ? 2 : 0) + (Same(c.Album, local.Album) ? 1 : 0))
        .ThenBy(c => Math.Abs(c.DurationMs - local.DurationMs))
        .FirstOrDefault();

    static bool IsClose(LocalTrack local, SongCandidate c) =>
        local.DurationMs <= 0 || Math.Abs(c.DurationMs - local.DurationMs) <= CloseMs;

    static bool SameArtist(LocalTrack local, SongCandidate c) =>
        local.Artist.Trim().Length == 0 || c.Artists.Any(a => a.Length > 0
            && (local.Artist.Contains(a, StringComparison.OrdinalIgnoreCase) || a.Contains(MainArtist(local.Artist), StringComparison.OrdinalIgnoreCase)));

    static bool SameSong(SongCandidate c, LocalTrack local) => Same(CleanTitle(c.Title), CleanTitle(local.Title));

    public static string MainArtist(string artists) =>
        artists.Split([',', ';', '&'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    // "Song (feat. Someone) - Remastered 2011" -> "Song"
    public static string CleanTitle(string title)
    {
        var clean = Extras().Replace(title, " ");
        var dash = clean.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0) clean = clean[..dash];
        clean = clean.Trim();
        return clean.Length > 0 ? clean : title.Trim();
    }

    [GeneratedRegex(@"\s*(\([^)]*\)|\[[^\]]*\])\s*")]
    private static partial Regex Extras();

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
