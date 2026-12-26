using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace LyricsStatus.Services;

public sealed record LyricLine(double Time, string Text);

public sealed class SpotifyLyrics(HttpClient http, Dispatcher ui, Func<IntPtr> hostWindow)
{
    const string LyricsUrl = "https://spclient.wg.spotify.com/color-lyrics/v2/track/{0}?format=json&vocalRemoval=false&market=from_token";

    string? _token, _clientToken, _userAgent;
    DateTime _expires, _blockedUntil;
    readonly Dictionary<string, IReadOnlyList<LyricLine>> _cache = [];

    public async Task EnsureTokenAsync(string spDc, bool force = false, bool wantProfile = false)
    {
        if (!force && _token is not null && DateTime.UtcNow < _expires.AddMinutes(-2)) return;
        await ui.InvokeAsync(() => CaptureAsync(spDc, wantProfile, wantSearch: false)).Task.Unwrap();
    }

    async Task CaptureAsync(string spDc, bool wantProfile, bool wantSearch)
    {
        var env = await CoreWebView2Environment.CreateAsync(null, Paths.WebViewData);
        var options = env.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        var controller = await env.CreateCoreWebView2ControllerAsync(hostWindow(), options);
        try
        {
            controller.IsVisible = false;
            var web = controller.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.IsMuted = true;

            var cookie = web.CookieManager.CreateCookie("sp_dc", spDc, ".spotify.com", "/");
            cookie.IsSecure = true;
            cookie.IsHttpOnly = true;
            cookie.SameSite = CoreWebView2CookieSameSiteKind.Lax;
            web.CookieManager.AddOrUpdateCookie(cookie);

            var tokenTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var profileTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var searchTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            web.WebResourceResponseReceived += async (_, e) =>
            {
                var uri = e.Request.Uri;
                if (wantSearch && uri.Contains("api-partner.spotify.com/pathfinder"))
                {
                    try
                    {
                        if (e.Request.Method != "POST" || e.Response.StatusCode != 200 || e.Request.Content is not { } sent) return;
                        using var reader = new StreamReader(sent);
                        var query = await reader.ReadToEndAsync();
                        if (query.Contains("\"searchTracks\"")) searchTcs.TrySetResult(query);
                    }
                    catch (Exception) { }
                    return;
                }
                if (wantProfile && uri.Contains("api-partner.spotify.com/pathfinder") && !profileTcs.Task.IsCompleted
                    && e.Response.StatusCode == 200)
                {
                    try
                    {
                        using var body = await e.Response.GetContentAsync();
                        using var reader = new StreamReader(body);
                        using var doc = JsonDocument.Parse(await reader.ReadToEndAsync());
                        if (doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("me", out var me)
                            && me.TryGetProperty("profile", out var profile) && profile.TryGetProperty("name", out var name)
                            && name.GetString() is { Length: > 0 } profileName)
                            profileTcs.TrySetResult(profileName);
                    }
                    catch (Exception) { }
                    return;
                }
                var target = uri.Contains("open.spotify.com/api/token") ? tokenTcs
                           : uri.Contains("clienttoken.spotify.com/v1/clienttoken") ? clientTcs
                           : null;
                if (target is null || target.Task.IsCompleted || e.Response.StatusCode != 200) return;
                try
                {
                    using var stream = await e.Response.GetContentAsync();
                    using var reader = new StreamReader(stream);
                    target.TrySetResult(await reader.ReadToEndAsync());
                }
                catch (Exception) { /* body not available: wait for the next one */ }
            };

            web.Navigate(wantSearch ? "https://open.spotify.com/search/hello/tracks" : "https://open.spotify.com/");
            string tokenJson;
            try { tokenJson = await tokenTcs.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException) { throw new HttpRequestException("Couldn't reach Spotify's web player (timeout)."); }
            string? clientJson = null;
            try { clientJson = await clientTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { }
            if (wantProfile)
            {
                try { ProfileName = await profileTcs.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
                catch (TimeoutException) { ProfileName = null; }
            }

            if (wantSearch)
            {
                try { _searchQuery = await searchTcs.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException) { }
            }

            using (var doc = JsonDocument.Parse(tokenJson))
            {
                var root = doc.RootElement;
                var anonymous = !root.TryGetProperty("isAnonymous", out var a) || a.GetBoolean();
                if (anonymous || !root.TryGetProperty("accessToken", out var t))
                    throw new SpotifyAuthException("Spotify returned an anonymous token: your sp_dc cookie is missing, wrong or expired.");
                _token = t.GetString();
                _expires = root.TryGetProperty("accessTokenExpirationTimestampMs", out var exp)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(exp.GetInt64()).UtcDateTime
                    : DateTime.UtcNow.AddMinutes(30);
            }
            if (clientJson is not null)
            {
                using var doc = JsonDocument.Parse(clientJson);
                if (doc.RootElement.TryGetProperty("granted_token", out var g) && g.TryGetProperty("token", out var ct))
                    _clientToken = ct.GetString();
            }
            _userAgent = web.Settings.UserAgent;
        }
        finally
        {
            controller.Close();
        }
    }

    public async Task<IReadOnlyList<LyricLine>> GetAsync(string trackId, string spDc, Action<string> log, CancellationToken ct)
    {
        if (_cache.TryGetValue(trackId, out var cached)) return cached;
        if (DateTime.UtcNow < _blockedUntil)
        {
            log("Still waiting for Spotify's lyrics limit, skipping this song.");
            return [];
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await EnsureTokenAsync(spDc, force: attempt > 0);
            using var req = new HttpRequestMessage(HttpMethod.Get, string.Format(LyricsUrl, Uri.EscapeDataString(trackId)));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.TryAddWithoutValidation("App-Platform", "WebPlayer");
            if (_clientToken is not null) req.Headers.TryAddWithoutValidation("client-token", _clientToken);
            if (_userAgent is not null) req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);

            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
            if (res.StatusCode == HttpStatusCode.NotFound) return Remember(trackId, []);
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wait = Math.Max(RateLimitedException.WaitOf(res, 60), 5);
                _blockedUntil = DateTime.UtcNow.AddSeconds(wait);
                log($"Spotify: too many lyrics requests, skipping this song (waiting {wait:0} s).");
                return [];
            }
            if (!res.IsSuccessStatusCode)
            {
                log($"Spotify answered {(int)res.StatusCode} when asking for the lyrics.");
                return [];
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("lyrics", out var lyrics) ||
                !lyrics.TryGetProperty("syncType", out var sync) || sync.GetString() != "LINE_SYNCED")
                return Remember(trackId, []);

            var lines = lyrics.GetProperty("lines").EnumerateArray()
                .Select(l => new LyricLine(
                    double.Parse(l.GetProperty("startTimeMs").GetString() ?? "0") / 1000.0,
                    (l.TryGetProperty("words", out var w) ? w.GetString() : "")?.Trim() ?? ""))
                .OrderBy(l => l.Time)
                .ToList();
            return Remember(trackId, lines);
        }
        return [];
    }

    const string SearchUrl = "https://api-partner.spotify.com/pathfinder/v2/query";
    static readonly TimeSpan LearnEvery = TimeSpan.FromMinutes(30);

    // The web player's own song search. Spotify changes its hash now and then: when it stops working,
    // the new query is copied from the web player itself.
    string _searchQuery = """
        {"variables":{"includePreReleases":false,"includeAlbumPreReleases":false,"numberOfTopResults":20,"searchTerm":"","offset":0,
        "limit":20,"includeAudiobooks":true,"includeAuthors":true,"includeEpisodeContentRatingsV2":true},"operationName":"searchTracks",
        "extensions":{"persistedQuery":{"version":1,"sha256Hash":"b02683192a98dde7966b5e6655a79eeb62713eab703eda9902c932818dd52751"}}}
        """;
    DateTime _nextLearn;

    public async Task<SongCandidate?> FindAsync(LocalTrack song, string spDc, Action<string> log, CancellationToken ct)
    {
        string[] searches =
        [
            $"{song.Title} {song.Artist}".Trim(),
            $"{SongMatch.CleanTitle(song.Title)} {SongMatch.MainArtist(song.Artist)}".Trim(),
            $"{song.Title} {song.Album}".Trim(),
        ];
        foreach (var search in searches.Distinct())
            if (SongMatch.Best(song, await SearchAsync(search, spDc, log, ct)) is { } match) return match;
        return null;
    }

    async Task<IReadOnlyList<SongCandidate>> SearchAsync(string text, string spDc, Action<string> log, CancellationToken ct)
    {
        var (renewed, learned) = (false, false);
        while (true)
        {
            if (DateTime.UtcNow < _blockedUntil)
                throw new RateLimitedException("Spotify", (_blockedUntil - DateTime.UtcNow).TotalSeconds);
            await EnsureTokenAsync(spDc);
            var query = JsonNode.Parse(_searchQuery)!;
            query["variables"]!["searchTerm"] = text;
            using var req = SpclientRequest(SearchUrl);
            req.Method = HttpMethod.Post;
            req.Content = new StringContent(query.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && !renewed)
            {
                renewed = true;
                await EnsureTokenAsync(spDc, force: true);
                continue;
            }
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wait = Math.Max(RateLimitedException.WaitOf(res, 60), 5);
                _blockedUntil = DateTime.UtcNow.AddSeconds(wait);
                throw new RateLimitedException("Spotify", wait);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            if (res.StatusCode == HttpStatusCode.PreconditionFailed || body.Contains("PersistedQueryNotFound"))
            {
                if (learned || DateTime.UtcNow < _nextLearn)
                    throw new HttpRequestException("Spotify changed its song search and Lyricat couldn't follow it.");
                learned = true;
                _nextLearn = DateTime.UtcNow + LearnEvery;
                log("Spotify changed its song search, learning the new one...");
                await ui.InvokeAsync(() => CaptureAsync(spDc, wantProfile: false, wantSearch: true)).Task.Unwrap();
                continue;
            }
            if (!res.IsSuccessStatusCode)
                throw new HttpRequestException($"Spotify answered {(int)res.StatusCode} when looking for the song.");
            return ReadCandidates(body);
        }
    }

    static List<SongCandidate> ReadCandidates(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var found = new List<SongCandidate>();
        foreach (var entry in doc.RootElement.GetProperty("data").GetProperty("searchV2").GetProperty("tracksV2").GetProperty("items").EnumerateArray())
        {
            if (!entry.TryGetProperty("item", out var item) || !item.TryGetProperty("data", out var song)
                || !song.TryGetProperty("id", out var id) || id.GetString() is not { Length: > 0 } trackId) continue;
            found.Add(new SongCandidate(trackId, song.GetProperty("name").GetString() ?? "",
                song.GetProperty("artists").GetProperty("items").EnumerateArray()
                    .Select(a => a.GetProperty("profile").GetProperty("name").GetString() ?? "").ToList(),
                song.GetProperty("albumOfTrack").GetProperty("name").GetString() ?? "",
                song.GetProperty("duration").GetProperty("totalMilliseconds").GetInt32(), CoverOf(song)));
        }
        return found;
    }

    static string? CoverOf(JsonElement song) =>
        song.GetProperty("albumOfTrack").TryGetProperty("coverArt", out var art) && art.ValueKind == JsonValueKind.Object
        && art.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array
            ? sources.EnumerateArray()
                .Select(s => (Url: s.TryGetProperty("url", out var u) ? u.GetString() : null,
                    Width: s.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : 0))
                .OrderBy(s => Math.Abs(s.Width - 300)).FirstOrDefault().Url
            : null;

    const string FeaturesUrl = "https://spclient.wg.spotify.com/audio-attributes/v1/audio-features/{0}?format=json";
    readonly Dictionary<string, TrackFeatures> _features = [];

    public async Task<TrackFeatures> GetFeaturesAsync(string trackId, string spDc, CancellationToken ct)
    {
        if (_features.TryGetValue(trackId, out var known)) return known;
        if (DateTime.UtcNow < _blockedUntil) return TrackFeatures.Unknown;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await EnsureTokenAsync(spDc, force: attempt > 0);
            using var res = await http.SendAsync(SpclientRequest(string.Format(FeaturesUrl, Uri.EscapeDataString(trackId))), ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
            if (res.StatusCode == HttpStatusCode.NotFound) return _features[trackId] = TrackFeatures.Unknown;
            if (!res.IsSuccessStatusCode) return TrackFeatures.Unknown;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.TryGetProperty("audio_features", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
                root = list[0];
            double? Number(string name, double min, double max) =>
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.Number && v.GetDouble() is var d && d >= min && d <= max ? d : null;
            var features = new TrackFeatures(Number("tempo", 30, 300), Number("energy", 0, 1),
                Number("danceability", 0, 1), Number("speechiness", 0, 1));
            if (_features.Count > 500) _features.Clear();
            return _features[trackId] = features;
        }
        return TrackFeatures.Unknown;
    }

    public string? ProfileName { get; private set; }

    HttpRequestMessage SpclientRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.TryAddWithoutValidation("App-Platform", "WebPlayer");
        if (_clientToken is not null) req.Headers.TryAddWithoutValidation("client-token", _clientToken);
        if (_userAgent is not null) req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        return req;
    }

    IReadOnlyList<LyricLine> Remember(string id, IReadOnlyList<LyricLine> lines)
    {
        if (_cache.Count > 200) _cache.Clear();
        _cache[id] = lines;
        return lines;
    }
}

public sealed record TrackFeatures(double? Tempo, double? Energy, double? Danceability, double? Speechiness)
{
    public static readonly TrackFeatures Unknown = new(null, null, null, null);
}
