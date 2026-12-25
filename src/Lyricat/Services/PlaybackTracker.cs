using System.Text.Json;

namespace LyricsStatus.Services;

// Pending: a new song is playing here and Spotify hasn't said which one it is yet.
public sealed record PlaybackState(Playback? Playback, bool Pending = false);

// Follows the player through Windows and only asks Spotify when the song changes.
// Music on other devices isn't visible to Windows, so while nothing plays here Spotify is asked now and then.
public sealed class PlaybackTracker(ILocalPlayer windows, SpotifyApi spotify, Action<string> log) : IPlaybackSource
{
    const int MaxAsks = 3;
    static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(0.7);
    static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(2);
    static readonly TimeSpan NetworkRetry = TimeSpan.FromSeconds(10);
    static readonly TimeSpan RemoteEvery = TimeSpan.FromSeconds(30);
    static readonly TimeSpan IdleEvery = TimeSpan.FromSeconds(60);

    readonly Dictionary<string, Playback> _known = [];
    string? _key;
    Playback? _match, _remote;
    int _asks;
    DateTime _nextAsk, _nextRemote;

    public async Task<PlaybackState> ReadAsync(CancellationToken ct)
    {
        var local = await windows.ReadAsync(ct);
        var now = DateTime.UtcNow;
        if (local is not null && local.Key != _key)
        {
            _key = local.Key;
            _match = _known.GetValueOrDefault(local.Key);
            _asks = 0;
            _nextAsk = now + SettleTime;
        }
        if (local is not { IsPlaying: true }) return new(await ElsewhereAsync(local, now, ct));

        _remote = null;
        _nextRemote = now + IdleEvery;
        if (_match is null && _asks < MaxAsks && now >= _nextAsk && now >= SpotifyApi.BlockedUntil)
            await IdentifyAsync(local, now, ct);
        if (_match is null) return new(null, Pending: _asks < MaxAsks && now >= SpotifyApi.BlockedUntil);
        return new(Merge(_match, local));
    }

    static Playback Merge(Playback song, LocalTrack local) => song with
    {
        ProgressMs = (int)(local.Position * 1000), IsPlaying = local.IsPlaying, FetchedAt = local.ReadAt,
    };

    async Task IdentifyAsync(LocalTrack local, DateTime now, CancellationToken ct)
    {
        var (answered, song) = await AskAsync(ct);
        if (!answered)
        {
            _nextAsk = now + NetworkRetry;
            return;
        }
        if (song is not null && IsSame(song, local))
        {
            if (_known.Count > 500) _known.Clear();
            _match = _known[local.Key] = song;
            return;
        }
        // Spotify can take a moment to notice the change.
        _nextAsk = now + AskAgain;
        if (++_asks == MaxAsks) log($"Spotify doesn't recognize \"{local.Title}\", skipping it.");
    }

    static bool IsSame(Playback song, LocalTrack local) =>
        string.Equals(song.Title.Trim(), local.Title.Trim(), StringComparison.OrdinalIgnoreCase)
        || (local.DurationMs > 0 && Math.Abs(song.DurationMs - local.DurationMs) < 50);

    async Task<Playback?> ElsewhereAsync(LocalTrack? local, DateTime now, CancellationToken ct)
    {
        if (now >= _nextRemote && now >= SpotifyApi.BlockedUntil)
        {
            var (answered, song) = await AskAsync(ct);
            if (answered) _remote = song;
            _nextRemote = now + (_remote is { IsPlaying: true } ? RemoteEvery : IdleEvery);
            if (_remote is { IsPlaying: true } p)
            {
                var ends = now.AddSeconds(Math.Max(p.DurationMs / 1000.0 - p.PositionAt(now) + 1, 3));
                if (ends < _nextRemote) _nextRemote = ends;
            }
        }
        if (_remote is { IsPlaying: true } playing)
            return playing.PositionAt(now) * 1000 < playing.DurationMs + 5000 ? playing : playing with { IsPlaying = false };
        return local is not null && _match is not null ? Merge(_match, local) : _remote;
    }

    async Task<(bool Answered, Playback? Song)> AskAsync(CancellationToken ct)
    {
        try { return (true, await spotify.CurrentAsync(ct)); }
        catch (RateLimitedException e) { log(e.Message); }
        catch (HttpRequestException e) { log($"Network: {e.Message}"); }
        catch (JsonException) { log("Spotify sent an answer that makes no sense, trying again soon."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { log("Spotify took too long to answer."); }
        return (false, null);
    }
}
