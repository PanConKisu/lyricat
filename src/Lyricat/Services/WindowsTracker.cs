using System.Text.Json;

namespace LyricsStatus.Services;

public interface IPlaybackSource
{
    Task<PlaybackState> ReadAsync(CancellationToken ct);
}

// Follows the player through Windows alone, without the Spotify app's Client ID and Secret.
// The one thing Windows doesn't know is the song's ID, so it's looked up by name to get the lyrics.
public sealed class WindowsTracker(
    ILocalPlayer windows, Func<LocalTrack, CancellationToken, Task<SongCandidate?>> find, Action<string> log) : IPlaybackSource
{
    static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(0.7);
    static readonly TimeSpan NetworkRetry = TimeSpan.FromSeconds(10);
    // Windows can still have the previous cover for a moment after the title changes.
    static readonly TimeSpan[] CoverReads = [TimeSpan.Zero, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4)];

    readonly Dictionary<string, SongCandidate> _known = [];
    string? _key;
    SongCandidate? _song;
    bool _searched;
    byte[]? _cover;
    int _coverReads;
    DateTime _settled, _nextSearch;

    public async Task<PlaybackState> ReadAsync(CancellationToken ct)
    {
        var local = await windows.ReadAsync(ct);
        if (local is null) return new(null);
        var now = DateTime.UtcNow;
        if (local.Key != _key)
        {
            _key = local.Key;
            _song = _known.GetValueOrDefault(local.Key);
            _searched = false;
            _coverReads = 0;
            _settled = _nextSearch = now + SettleTime;
        }
        if (now < _settled) return new(null, Pending: local.IsPlaying);

        if (_coverReads < CoverReads.Length && now >= _settled + CoverReads[_coverReads])
        {
            _coverReads++;
            var cover = await windows.ReadCoverAsync(ct);
            if (cover is null || _cover is null || !cover.AsSpan().SequenceEqual(_cover)) _cover = cover;
        }
        if (_song is null && !_searched && local.IsPlaying && now >= _nextSearch) await SearchAsync(local, ct);

        return new(new Playback(_song?.Id ?? Playback.UnknownId + local.Key, local.Title, local.Artist, _song?.CoverUrl,
            (int)(local.Position * 1000), local.DurationMs, local.IsPlaying, local.ReadAt) { Cover = _cover });
    }

    async Task SearchAsync(LocalTrack local, CancellationToken ct)
    {
        try
        {
            _song = await find(local, ct);
            _searched = true;
            if (_song is null)
            {
                log($"Couldn't find \"{local.Title}\" on Spotify, so it goes without lyrics.");
                return;
            }
            if (_known.Count > 500) _known.Clear();
            _known[local.Key] = _song;
            return;
        }
        catch (RateLimitedException e)
        {
            log(e.Message);
            _nextSearch = DateTime.UtcNow.AddSeconds(e.RetryAfter);
            return;
        }
        catch (HttpRequestException e) { log($"Network: {e.Message}"); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            log("Spotify sent an answer that makes no sense, trying again soon.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { log("Spotify took too long to answer."); }
        _nextSearch = DateTime.UtcNow + NetworkRetry;
    }
}
