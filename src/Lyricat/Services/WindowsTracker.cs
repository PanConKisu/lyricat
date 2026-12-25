using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FindFunc = System.Func<LyricsStatus.Services.LocalTrack, System.Threading.CancellationToken, System.Threading.Tasks.Task<LyricsStatus.Services.SongCandidate?>>;
using LogAction = System.Action<string>;
using StateTask = System.Threading.Tasks.Task<LyricsStatus.Services.PlaybackState>;

namespace LyricsStatus.Services;

public sealed record Playback(
    string Id, string Title, string Artist, string? CoverUrl,
    int ProgressMs, int DurationMs, bool IsPlaying, DateTime FetchedAt)
{
    public const string UnknownId = "unknown:";

    public byte[]? Cover { get; init; }
    public bool HasId => !Id.StartsWith(UnknownId);

    public double PositionAt(DateTime now) =>
        (ProgressMs + (IsPlaying ? (now - FetchedAt).TotalMilliseconds : 0)) / 1000.0;
}

public sealed class SpotifyAuthException(string message) : Exception(message);

public sealed class RateLimitedException(string service, double retryAfter)
    : Exception($"{service} answered 429 (retry after {retryAfter:0.#} s)")
{
    public double RetryAfter { get; } = retryAfter;

    public static double WaitOf(HttpResponseMessage res, double fallback) =>
        res.Headers.RetryAfter is not { } header ? fallback
        : header.Delta?.TotalSeconds ?? (header.Date is { } date ? Math.Max((date - DateTimeOffset.UtcNow).TotalSeconds, 0) : fallback);
}

public sealed record PlaybackState(Playback? Playback, bool Pending = false);

public interface IPlaybackSource
{
    StateTask ReadAsync(CancellationToken ct);
}

// Follows the player through Windows. The one thing Windows doesn't know is the song's ID,
// so it's looked up by name to get the lyrics.
public sealed class WindowsTracker(
    ILocalPlayer windows, FindFunc find, LogAction log) : IPlaybackSource
{
    static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(0.7);
    static readonly TimeSpan NetworkRetry = TimeSpan.FromSeconds(10);
    // Windows can still have the previous cover for a moment after the title changes.
    static readonly TimeSpan[] CoverReads = new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4) };

    readonly Dictionary<string, SongCandidate> _known = new();
    string? _key;
    SongCandidate? _song;
    bool _searched;
    byte[]? _cover;
    int _coverReads;
    DateTime _settled, _nextSearch;

    public async StateTask ReadAsync(CancellationToken ct)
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

        if (CoverReads.Length > _coverReads && now >= _settled + CoverReads[_coverReads])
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
                log($"Couldn't find \"{local.Title}\" on Spotify.");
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
