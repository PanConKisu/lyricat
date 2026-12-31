using System.Text.Json;
using Windows.Media.Control;

namespace LyricsStatus.Services;

public sealed class Loudness
{
    double _low, _short, _peak, _heard, _level, _lastHeard = -100;
    volatile bool _ready, _reset;

    public bool Ready => _ready;
    public double Level => Volatile.Read(ref _level);
    public double LastHeard => Volatile.Read(ref _lastHeard);

    public void Reset() { _ready = false; _reset = true; }

    public void Add(ReadOnlySpan<float> mono, double rate)
    {
        if (_reset) { _reset = false; _ready = false; _short = _peak = _heard = 0; }
        if (mono.IsEmpty) return;

        var k = 1 - Math.Exp(-2 * Math.PI * 150 / rate);
        double full = 0, bass = 0;
        foreach (var x in mono)
        {
            _low += k * (x - _low);
            full += x * x;
            bass += _low * _low;
        }
        var now = Math.Sqrt(full / mono.Length) + Math.Sqrt(bass / mono.Length);
        if (now < 0.005) return;

        var seconds = mono.Length / rate;
        Volatile.Write(ref _lastHeard, BeatListener.Now);
        _heard += seconds;
        _short += (now - _short) * (1 - Math.Exp(-seconds / (now > _short ? 0.3 : 1.2)));
        _peak = Math.Max(_short, _peak * Math.Pow(0.5, seconds / 90));
        Volatile.Write(ref _level, _short / _peak);
        _ready = _heard > 4;
    }
}

public static class SongOffsets
{
    static readonly object Gate = new();
    static Dictionary<string, double>? _all;
    static string File_ => Path.Combine(Paths.Data, "offsets.json");
    static string Key(Playback p) => $"{p.Title}\n{p.Artist}";

    static Dictionary<string, double> All()
    {
        if (_all is not null) return _all;
        try { _all = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(File_)); }
        catch (Exception) { }
        return _all ??= [];
    }

    public static double Get(Playback p)
    {
        lock (Gate) return All().GetValueOrDefault(Key(p));
    }

    public static void Set(Playback p, double seconds)
    {
        lock (Gate)
        {
            var value = Math.Round(Math.Clamp(seconds, -5, 5), 1);
            if (value == 0) All().Remove(Key(p)); else All()[Key(p)] = value;
            try { File.WriteAllText(File_, JsonSerializer.Serialize(All())); } catch (Exception) { }
        }
    }
}

public sealed class MediaControls
{
    GlobalSystemMediaTransportControlsSessionManager? _manager;

    public Task ToggleAsync() => RunAsync(async s => await s.TryTogglePlayPauseAsync());
    public Task NextAsync() => RunAsync(async s => await s.TrySkipNextAsync());
    public Task PreviousAsync() => RunAsync(async s => await s.TrySkipPreviousAsync());
    public Task SeekAsync(TimeSpan to) => RunAsync(async s => await s.TryChangePlaybackPositionAsync(to.Ticks));

    public Task SeekByAsync(TimeSpan by) => RunAsync(async s =>
    {
        var timeline = s.GetTimelineProperties();
        var position = timeline.Position;
        if (s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            position += DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
        var target = position + by;
        await s.TryChangePlaybackPositionAsync(Math.Max(0, target.Ticks));
    });

    public async Task<bool> IsPlayingAsync()
    {
        var playing = false;
        await RunAsync(s =>
        {
            playing = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            return Task.CompletedTask;
        });
        return playing;
    }

    async Task RunAsync(Func<GlobalSystemMediaTransportControlsSession, Task> command)
    {
        try
        {
            _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var spotify = _manager.GetSessions().FirstOrDefault(
                s => s.SourceAppUserModelId.Contains("spotify", StringComparison.OrdinalIgnoreCase));
            if (spotify is not null) await command(spotify);
        }
        catch (Exception) { _manager = null; }
    }
}
