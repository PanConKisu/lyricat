namespace LyricsStatus.Services;

public sealed record SongCandidate(string Id, string Title, IReadOnlyList<string> Artists, string Album, int DurationMs);

// Picks which search result is the song Windows says is playing.
public static class SongMatch
{
    // Windows reports some songs about a second shorter than Spotify does.
    const int CloseMs = 2500;

    public static SongCandidate? Best(LocalTrack local, IEnumerable<SongCandidate> candidates) => candidates
        .Where(c => SameArtist(local, c) && IsClose(local, c) && (local.DurationMs > 0 || Same(c.Title, local.Title)))
        .OrderByDescending(c => (Same(c.Title, local.Title) ? 2 : 0) + (Same(c.Album, local.Album) ? 1 : 0))
        .ThenBy(c => Math.Abs(c.DurationMs - local.DurationMs))
        .FirstOrDefault();

    static bool IsClose(LocalTrack local, SongCandidate c) =>
        local.DurationMs <= 0 || Math.Abs(c.DurationMs - local.DurationMs) <= CloseMs;

    static bool SameArtist(LocalTrack local, SongCandidate c) =>
        local.Artist.Trim().Length == 0 || c.Artists.Any(a => a.Length > 0 && local.Artist.Contains(a, StringComparison.OrdinalIgnoreCase));

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
