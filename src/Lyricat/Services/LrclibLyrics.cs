using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LinesList = System.Collections.Generic.IReadOnlyList<LyricsStatus.Services.LyricLine>;
using LinesTask = System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<LyricsStatus.Services.LyricLine>>;
using NullableLinesTask = System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<LyricsStatus.Services.LyricLine>?>;
using LyricsDict = System.Collections.Generic.Dictionary<string, System.Collections.Generic.IReadOnlyList<LyricsStatus.Services.LyricLine>>;
using LogAction = System.Action<string>;

namespace LyricsStatus.Services;

public sealed partial class LrclibLyrics(HttpClient http)
{
    const string ExactUrl = "https://lrclib.net/api/get";
    const string SearchUrl = "https://lrclib.net/api/search";
    const int CloseMs = 2500;
    // The status waits for this answer, so a slow LRCLIB can't be allowed to hold it for long.
    static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(8);

    readonly LyricsDict _cache = new();

    public async LinesTask GetAsync(Playback song, LogAction log, CancellationToken ct)
    {
        var key = $"{song.Title}\n{song.Artist}\n{song.DurationMs}";
        if (_cache.TryGetValue(key, out var cached)) return cached;

        var artist = SongMatch.MainArtist(song.Artist);
        var title = song.Title.Trim();
        if (title.Length == 0 || artist.Length == 0) return Remember(key, Array.Empty<LyricLine>());

        var isInstrumental = IsInstrumentalVersion(title);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxWait);

        try
        {
            var exact = await TryExactAsync(title, artist, song.DurationMs, isInstrumental, limit.Token);
            if (exact is { Count: > 0 }) return Remember(key, exact);

            if (!isInstrumental)
            {
                var cleanTitle = SongMatch.CleanTitle(title);
                if (!string.Equals(cleanTitle, title, StringComparison.OrdinalIgnoreCase))
                {
                    var cleanExact = await TryExactAsync(cleanTitle, artist, song.DurationMs, false, limit.Token);
                    if (cleanExact is { Count: > 0 }) return Remember(key, cleanExact);
                }

                var searched = await TrySearchAsync(song, cleanTitle, artist, limit.Token);
                if (searched is { Count: > 0 }) return Remember(key, searched);
            }
        }
        catch (HttpRequestException e)
        {
            log($"LRCLIB: {e.Message}");
            return Array.Empty<LyricLine>();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log("LRCLIB took too long to answer.");
            return Array.Empty<LyricLine>();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            log("LRCLIB sent an answer that makes no sense.");
            return Array.Empty<LyricLine>();
        }

        return Remember(key, Array.Empty<LyricLine>());
    }

    public static bool IsInstrumentalVersion(string title) =>
        InstrumentalTag().IsMatch(title);

    async NullableLinesTask TryExactAsync(string title, string artist, int durationMs, bool wantInstrumental, CancellationToken ct)
    {
        var url = $"{ExactUrl}?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}"
                + (durationMs > 0 ? $"&duration={Math.Round(durationMs / 1000.0)}" : "");
        using var res = await http.GetAsync(url, ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return ReadSynced(doc.RootElement, durationMs, wantInstrumental);
    }

    async NullableLinesTask TrySearchAsync(Playback song, string cleanTitle, string artist, CancellationToken ct)
    {
        var url = $"{SearchUrl}?track_name={Uri.EscapeDataString(cleanTitle)}&artist_name={Uri.EscapeDataString(artist)}";
        using var res = await http.GetAsync(url, ct);
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        LinesList? bestLines = null;
        var bestScore = int.MaxValue;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("instrumental", out var inst) && inst.ValueKind == JsonValueKind.True) continue;
            if (!item.TryGetProperty("syncedLyrics", out var synced) || synced.GetString() is not { Length: > 0 } lrc) continue;

            var itemTitle = item.TryGetProperty("trackName", out var tn) ? tn.GetString() ?? "" : "";
            var itemArtist = item.TryGetProperty("artistName", out var an) ? an.GetString() ?? "" : "";
            var durationSec = item.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number ? dur.GetDouble() : 0;
            var itemDurationMs = (int)Math.Round(durationSec * 1000);

            if (IsInstrumentalVersion(itemTitle)) continue;
            if (!ArtistMatches(song.Artist, artist, itemArtist)) continue;
            if (song.DurationMs > 0 && itemDurationMs > 0 && Math.Abs(itemDurationMs - song.DurationMs) > CloseMs) continue;

            var exactTitle = string.Equals(itemTitle.Trim(), song.Title.Trim(), StringComparison.OrdinalIgnoreCase);
            var cleanMatch = string.Equals(SongMatch.CleanTitle(itemTitle), cleanTitle, StringComparison.OrdinalIgnoreCase);
            if (!exactTitle && !cleanMatch) continue;

            var lines = ParseLrc(lrc);
            if (lines.Count == 0) continue;

            var diff = song.DurationMs > 0 && itemDurationMs > 0 ? Math.Abs(itemDurationMs - song.DurationMs) : 0;
            var score = diff + (exactTitle ? 0 : 1000);
            if (bestScore > score)
            {
                bestScore = score;
                bestLines = lines;
            }
        }

        return bestLines;
    }

    static bool ArtistMatches(string fullArtist, string mainArtist, string candidateArtist)
    {
        if (string.IsNullOrWhiteSpace(candidateArtist)) return false;
        var candMain = SongMatch.MainArtist(candidateArtist);
        return fullArtist.Contains(candMain, StringComparison.OrdinalIgnoreCase)
            || candidateArtist.Contains(mainArtist, StringComparison.OrdinalIgnoreCase);
    }

    static LinesList? ReadSynced(JsonElement root, int expectedDurationMs, bool wantInstrumental)
    {
        if (root.TryGetProperty("instrumental", out var inst) && inst.ValueKind == JsonValueKind.True) return null;
        if (!root.TryGetProperty("syncedLyrics", out var synced) || synced.GetString() is not { Length: > 0 } lrc) return null;

        var itemTitle = root.TryGetProperty("trackName", out var tn) ? tn.GetString() ?? "" : "";
        if (!wantInstrumental && IsInstrumentalVersion(itemTitle)) return null;

        var durationSec = root.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number ? dur.GetDouble() : 0;
        var itemDurationMs = (int)Math.Round(durationSec * 1000);
        if (expectedDurationMs > 0 && itemDurationMs > 0 && Math.Abs(itemDurationMs - expectedDurationMs) > CloseMs) return null;
        return ParseLrc(lrc);
    }

    public static LinesList ParseLrc(string lrc)
    {
        var list = new List<LyricLine>();
        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var matches = Timestamp().Matches(line);
            if (matches.Count == 0) continue;

            var last = matches[^1];
            var text = line[(last.Index + last.Length)..].Trim();

            foreach (Match m in matches)
            {
                var min = int.Parse(m.Groups[1].Value);
                var sec = int.Parse(m.Groups[2].Value);
                var fracStr = m.Groups[3].Value;
                var frac = double.Parse(fracStr) / Math.Pow(10, fracStr.Length);
                list.Add(new LyricLine(min * 60 + sec + frac, text));
            }
        }
        return list.OrderBy(l => l.Time).ToList();
    }

    [GeneratedRegex(@"(\(|\[|\s-\s)\s*(instrumental|off\s*vocal|karaoke|minus\s*one|inst\.?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InstrumentalTag();
    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})\.(\d{1,3})\]")]
    private static partial Regex Timestamp();

    LinesList Remember(string key, LinesList lines)
    {
        if (_cache.Count > 200) _cache.Clear();
        _cache[key] = lines;
        return lines;
    }
}
