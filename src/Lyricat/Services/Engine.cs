using System.Text.Json.Nodes;

namespace LyricsStatus.Services;

public abstract record EngineEvent;
public sealed record ConnectedEvent(DiscordUser User) : EngineEvent;
public sealed record ReadyEvent : EngineEvent;
public sealed record TrackEvent(Playback Playback, IReadOnlyList<LyricLine> Lines, string? Source = null) : EngineEvent;
public sealed record PlaybackEvent(Playback Playback) : EngineEvent;
public sealed record LineEvent(int Index, int GroupStart, int GroupEnd, string StatusText) : EngineEvent;
public sealed record StatusEvent(string Text) : EngineEvent;
public sealed record SongStatsEvent(int Changes, double PlayedSeconds) : EngineEvent;
public sealed record PausedEvent : EngineEvent;
public sealed record FeaturesEvent(TrackFeatures Features) : EngineEvent;
public sealed record LogEvent(string Message) : EngineEvent;
public sealed record StoppedEvent(string? Error) : EngineEvent;

public sealed class Engine(HttpClient http, SpotifyLyrics lyrics, ILocalPlayer player)
{
    static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(0.5);
    static readonly TimeSpan LyricsRetry = TimeSpan.FromSeconds(10);

    public event Action<EngineEvent>? Changed;
    void Emit(EngineEvent e) => Changed?.Invoke(e);
    void Log(string m) => Emit(new LogEvent(m));

    public async Task RunAsync(Func<Settings> settings, CancellationToken ct)
    {
        string? error = null;
        DiscordClient? discord = null;
        JsonNode? original = null;
        var sentAnything = false;
        try
        {
            var spDc = Secrets.Get(Secrets.SpDc);
            discord = new DiscordClient(http, Secrets.Get(Secrets.DiscordToken));
            var lrclib = new LrclibLyrics(http);

            Log("Connecting to Discord...");
            var me = await discord.GetMeAsync(ct);
            original = await discord.GetStatusAsync(ct);
            Emit(new ConnectedEvent(me));

            Log("Connecting to Spotify...");
            var tracker = new WindowsTracker(player, (song, stop) => lyrics.FindAsync(song, spDc, Log, stop), Log);
            await lyrics.EnsureTokenAsync(spDc);
            Log("All connected. Play something on Spotify on this PC!");
            Emit(new ReadyEvent());

            var state = new PlaybackState(null);
            var nextRead = DateTime.MinValue;
            string? trackId = null, lastSent = null;
            Playback? lastPlayback = null;
            (int, int, int)? lastLineKey = null;
            var pausedShown = false;
            IReadOnlyList<LyricLine> lines = [];
            var nextAllowed = DateTime.MinValue;
            var lyricsRetryAt = DateTime.MaxValue;
            var songChanges = 0;
            var songSeconds = 0.0;
            var lastTick = DateTime.UtcNow;
            var nextStats = DateTime.MinValue;

            while (!ct.IsCancellationRequested)
            {
                var now = DateTime.UtcNow;
                if (state.Playback is { IsPlaying: true }) songSeconds += (now - lastTick).TotalSeconds;
                lastTick = now;
                if (now >= nextStats)
                {
                    nextStats = now.AddSeconds(1);
                    Emit(new SongStatsEvent(songChanges, songSeconds));
                }
                if (now >= nextRead)
                {
                    state = await tracker.ReadAsync(ct);
                    nextRead = DateTime.UtcNow + ReadEvery;
                    if (state.Playback is not null) Emit(new PlaybackEvent(state.Playback));
                }
                var playback = state.Playback;
                if (state.Pending)
                {
                    await Task.Delay(150, ct);
                    continue;
                }

                var s = settings();
                if (playback is not { IsPlaying: true })
                {
                    if (lastSent is not null)
                    {
                        if (!pausedShown)
                        {
                            pausedShown = true;
                            lastLineKey = null;
                            Emit(new PausedEvent());
                        }
                        if (DateTime.UtcNow >= nextAllowed)
                        {
                            try
                            {
                                await PausedAsync(discord, s, playback ?? lastPlayback, original, ct);
                                lastSent = null;
                                nextAllowed = DateTime.UtcNow.AddSeconds(s.UpdateInterval);
                            }
                            catch (RateLimitedException e) when (!s.StopOnRateLimit)
                            {
                                Log($"{e.Message}; waiting.");
                                nextAllowed = DateTime.UtcNow.AddSeconds(Math.Max(e.RetryAfter, s.UpdateInterval));
                            }
                            catch (Exception e) when (IsNetwork(e, ct))
                            {
                                Log($"Network: {Explain(e, "Discord")}");
                                nextAllowed = DateTime.UtcNow.AddSeconds(3);
                            }
                        }
                    }
                    await Task.Delay(lastSent is null ? 500 : 150, ct);
                    continue;
                }

                if (pausedShown)
                {
                    pausedShown = false;
                    if (lastSent is not null) Emit(new StatusEvent(DiscordClient.Clip(lastSent)));
                }

                lastPlayback = playback;
                var newTrack = playback.Id != trackId;
                if (newTrack || DateTime.UtcNow >= lyricsRetryAt)
                {
                    if (newTrack)
                    {
                        trackId = playback.Id;
                        songChanges = 0;
                        songSeconds = 0;
                    }
                    lastLineKey = null;
                    lyricsRetryAt = DateTime.MaxValue;
                    lines = [];
                    var source = "Spotify";
                    try
                    {
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        limit.CancelAfter(LyricsRetry);
                        if (playback.HasId) lines = await lyrics.GetAsync(playback.Id, spDc, Log, limit.Token);
                    }
                    catch (Exception e) when (IsNetwork(e, ct) || e is System.Text.Json.JsonException)
                    {
                        Log($"Couldn't get the lyrics, trying again soon: {Explain(e, "Spotify")}");
                        lyricsRetryAt = DateTime.UtcNow + LyricsRetry;
                    }
                    if (settings().FallbackLrclib && LyricsPicker.NeedsSecondOpinion(lines, playback.DurationMs))
                    {
                        var other = await lrclib.GetAsync(playback, Log, ct);
                        if (LyricsPicker.PreferSecond(lines, other)) (lines, source) = (other, "LRCLIB");
                    }
                    if (lines.Count > 0) lyricsRetryAt = DateTime.MaxValue;
                    var failed = lyricsRetryAt != DateTime.MaxValue;
                    if (!failed)
                        Log(lines.Count > 0
                            ? $"♫ {playback.Title} — {playback.Artist} ({lines.Count} lines via {source})"
                            : $"♫ {playback.Title} — {playback.Artist} (no synced lyrics)");
                    if (newTrack || lines.Count > 0) Emit(new TrackEvent(playback, lines, lines.Count > 0 ? source : null));

                    if (!failed)
                    {
                        var features = TrackFeatures.Unknown;
                        try { if (playback.HasId) features = await lyrics.GetFeaturesAsync(playback.Id, spDc, ct); }
                        catch (Exception ex) when (IsNetwork(ex, ct) || ex is System.Text.Json.JsonException) { }
                        if (features.Tempo is { } bpm)
                            Log($"Tempo: {bpm:0} BPM" + (features.Energy is { } en ? $", energy {en:0.00}" : ""));
                        Emit(new FeaturesEvent(features));
                    }
                }

                var songPos = playback.PositionAt(DateTime.UtcNow) + s.LyricsOffset + SongOffsets.Get(playback);
                var index = IndexAt(lines, songPos);
                var current = index >= 0 ? LineFor(lines, index, s, playback) : null;
                var text = StatusText(s, playback, current, lines.Count > 0);
                var (groupStart, groupEnd) = GroupFor(lines, index, s, playback);
                var lineKey = (index, groupStart, groupEnd);
                if (lineKey != lastLineKey)
                {
                    lastLineKey = lineKey;
                    Emit(new LineEvent(index, groupStart, groupEnd, text));
                }

                var skipShortPause = lines.Count > 0
                    && (index < 0 || IsInstrumental(lines[index].Text))
                    && lastSent is not null
                    && ShouldSkipPause(lines, index, songPos, playback.DurationMs / 1000.0, s.UpdateInterval);

                if (!skipShortPause && text != lastSent && DateTime.UtcNow >= nextAllowed)
                {
                    try
                    {
                        await discord.SetTextAsync(text, s.Emoji, ct);
                        sentAnything = true;
                        lastSent = text;
                        songChanges++;
                        Stats.Add();
                        nextAllowed = DateTime.UtcNow.AddSeconds(s.UpdateInterval);
                        Emit(new StatusEvent(DiscordClient.Clip(text)));
                    }
                    catch (RateLimitedException e) when (!s.StopOnRateLimit)
                    {
                        Log($"{e.Message}; waiting.");
                        nextAllowed = DateTime.UtcNow.AddSeconds(Math.Max(e.RetryAfter, s.UpdateInterval));
                    }
                    catch (Exception e) when (IsNetwork(e, ct))
                    {
                        Log($"Network: {Explain(e, "Discord")}");
                        // Discord may have received it even though its answer never came.
                        sentAnything = true;
                        nextAllowed = DateTime.UtcNow.AddSeconds(3);
                    }
                }

                await Task.Delay(150, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (RateLimitedException e)
        {
            error = $"Stopped: {e.Message}. Discord is rate-limiting you — wait a bit, and consider a slower update speed.";
        }
        catch (Exception e) when (e is SpotifyAuthException or DiscordAuthException)
        {
            error = e.Message;
        }
        catch (Exception e) when (IsNetwork(e, ct))
        {
            error = $"Couldn't connect: {Explain(e, "The server")}";
        }
        catch (Exception e)
        {
            error = $"Unexpected error: {e.Message}";
        }
        finally
        {
            if (discord is not null && sentAnything)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await discord.SetStatusAsync(original, cts.Token);
                    Log("Your original status is back.");
                }
                catch (Exception) { Log("Couldn't restore your original status — change it in Discord."); }
            }
            Emit(new StoppedEvent(error));
        }
    }

    // HttpClient reports a timeout as a cancellation, so it only counts as one when nobody pressed stop.
    static bool IsNetwork(Exception e, CancellationToken ct) =>
        !ct.IsCancellationRequested && e is (HttpRequestException or OperationCanceledException);

    static string Explain(Exception e, string service) =>
        e is OperationCanceledException ? $"{service} took too long to answer." : e.Message;

    static Task PausedAsync(DiscordClient discord, Settings s, Playback? p, JsonNode? original, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(s.PausedText)
            ? discord.SetStatusAsync(original, ct)
            : discord.SetTextAsync(PausedStatusText(s, p), s.Emoji, ct);

    public static string PausedStatusText(Settings s, Playback? p) =>
        p is null
            ? s.PausedText.Replace("{title}", "").Replace("{artist}", "").Trim()
            : s.PausedText.Replace("{title}", p.Title).Replace("{artist}", p.Artist);

    public static bool ShouldSkipPause(IReadOnlyList<LyricLine> lines, int index, double position, double durationSec, double intervalSec)
    {
        if (lines.Count == 0) return false;
        if (index < 0) return lines[0].Time - position < intervalSec;
        if (!IsInstrumental(lines[index].Text)) return false;

        for (var i = index + 1; i < lines.Count; i++)
        {
            if (!IsInstrumental(lines[i].Text))
                return lines[i].Time - position < intervalSec;
        }
        return durationSec > 0 && durationSec - position < intervalSec;
    }

    static int IndexAt(IReadOnlyList<LyricLine> lines, double position)
    {
        var i = -1;
        for (var k = 0; k < lines.Count && lines[k].Time <= position; k++) i = k;
        return i;
    }

    public static bool IsInstrumental(string text) => text.Length == 0 || text == "♪";

    public static string Separator(Settings s) =>
        string.IsNullOrWhiteSpace(s.JoinSeparator) ? " " : $" {s.JoinSeparator.Trim()} ";

    public static string LineFor(IReadOnlyList<LyricLine> lines, int index, Settings s, Playback? p = null)
    {
        string Show(int i) => IsInstrumental(lines[i].Text) ? s.PauseText : lines[i].Text;
        var (start, end) = GroupFor(lines, index, s, p);
        var text = Show(start);
        for (var i = start + 1; i <= end; i++) text += Separator(s) + Show(i);
        return text;
    }

    public static (int Start, int End) GroupFor(IReadOnlyList<LyricLine> lines, int index, Settings s, Playback? p = null)
    {
        if (!s.JoinFastLines || index < 0) return (index, index);
        var i = 0;
        while (i < lines.Count)
        {
            var end = i;
            while (end - i < 2 && end + 1 < lines.Count
                && lines[end + 1].Time - lines[i].Time < s.UpdateInterval
                && CanJoin(lines, i, end + 1, s, p)) end++;
            if (index <= end) return (i, end);
            i = end + 1;
        }
        return (index, index);
    }

    static bool CanJoin(IReadOnlyList<LyricLine> lines, int start, int next, Settings s, Playback? p)
    {
        if (IsInstrumental(lines[start].Text) || IsInstrumental(lines[next].Text)) return false;
        if (next + 1 < lines.Count && lines[next + 1].Time - lines[start].Time > Math.Max(8, s.UpdateInterval * 2.5)) return false;

        var text = lines[start].Text;
        for (var i = start + 1; i <= next; i++) text += Separator(s) + lines[i].Text;
        var status = s.StatusFormat
            .Replace("{title}", p?.Title ?? "").Replace("{artist}", p?.Artist ?? "")
            .Replace("{line}", text);
        return status.Length <= 128;
    }

    public static string StatusText(Settings s, Playback p, string? line, bool hasLyrics)
    {
        string Fill(string template) => template
            .Replace("{title}", p.Title).Replace("{artist}", p.Artist);
        if (!hasLyrics || line is null) return Fill(s.NoLyricsText);
        if (string.IsNullOrWhiteSpace(line)) return "";
        return Fill(s.StatusFormat).Replace("{line}", line);
    }
}
