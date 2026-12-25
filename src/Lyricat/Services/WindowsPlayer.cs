using Windows.Media.Control;

namespace LyricsStatus.Services;

public sealed record LocalTrack(
    string Title, string Artist, string Album, double Position, int DurationMs, bool IsPlaying, DateTime ReadAt)
{
    public string Key => $"{Title}\n{Artist}\n{Album}\n{DurationMs}";
}

public interface ILocalPlayer
{
    Task<LocalTrack?> ReadAsync(CancellationToken ct);
}

// What the Spotify app on this PC tells Windows' media controls. Reading it costs no Spotify requests.
public sealed class WindowsPlayer : ILocalPlayer
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);
    GlobalSystemMediaTransportControlsSessionManager? _manager;

    public async Task<LocalTrack?> ReadAsync(CancellationToken ct)
    {
        try
        {
            _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct).WaitAsync(Patience, ct);
            var session = _manager.GetSessions()
                .FirstOrDefault(s => s.SourceAppUserModelId.Contains("spotify", StringComparison.OrdinalIgnoreCase));
            if (session is null) return null;

            var media = await session.TryGetMediaPropertiesAsync().AsTask(ct).WaitAsync(Patience, ct);
            if (string.IsNullOrEmpty(media?.Title)) return null;
            var playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var timeline = session.GetTimelineProperties();
            var now = DateTime.UtcNow;
            var position = timeline.Position;
            if (playing && now > timeline.LastUpdatedTime.UtcDateTime) position += now - timeline.LastUpdatedTime.UtcDateTime;
            if (timeline.EndTime > TimeSpan.Zero && position > timeline.EndTime) position = timeline.EndTime;
            return new LocalTrack(media.Title, media.Artist ?? "", media.AlbumTitle ?? "",
                position.TotalSeconds, (int)timeline.EndTime.TotalMilliseconds, playing, now);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _manager = null;
            return null;
        }
    }
}
