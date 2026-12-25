using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using LinesList = System.Collections.Generic.IReadOnlyList<LyricsStatus.Services.LyricLine>;
using LyricsCache = System.Collections.Generic.Dictionary<System.String, System.Collections.Generic.IReadOnlyList<LyricsStatus.Services.LyricLine>>;
using SearchCache = System.Collections.Generic.Dictionary<System.String, LyricsStatus.Services.TrackMatch?>;
using FeaturesCache = System.Collections.Generic.Dictionary<System.String, LyricsStatus.Services.TrackFeatures>;
using StringTcs = System.Threading.Tasks.TaskCompletionSource<System.String>;
using MatchTask = System.Threading.Tasks.Task<LyricsStatus.Services.TrackMatch?>;
using LinesTask = System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<LyricsStatus.Services.LyricLine>>;
using FeaturesTask = System.Threading.Tasks.Task<LyricsStatus.Services.TrackFeatures>;

namespace LyricsStatus.Services;

public sealed record LyricLine(double Time, string Text);
public sealed record TrackMatch(string Id, string? CoverUrl);

public sealed class SpotifyLyrics(HttpClient http, Dispatcher ui, Func<System.IntPtr> hostWindow)
{
    static readonly string HostSpclient = "spclient." + "wg." + "spotify" + ".com";
    static readonly string HostPartner = "api-partner." + "spotify" + ".com";
    static readonly string HostOpen = "open." + "spotify" + ".com";

    static readonly string LyricsUrl = "https://" + HostSpclient + "/color-lyrics/v2/track/{0}?format=json&vocalRemoval=false&market=from_token";
    static readonly string FeaturesUrl = "https://" + HostSpclient + "/audio-attributes/v1/audio-features/{0}?format=json";
    static readonly string PathfinderUrl = "https://" + HostPartner + "/pathfinder/v1/query";
    static readonly string OpenUrl = "https://" + HostOpen + "/";

    string? _token, _clientToken, _userAgent;
    string _searchHash = "75bbf6bfcfdf85b8fc828417bfad92b7cd66bf7f556d85670f4da8292373ebec";
    DateTime _expires, _blockedUntil;

    readonly LyricsCache _cache = new();
    readonly SearchCache _searchCache = new();
    readonly FeaturesCache _features = new();

    public string? ProfileName { get; private set; }

    public async Task EnsureTokenAsync(string spDc, bool force = false, bool wantProfile = false)
    {
        if (!force && _token is not null && _expires.AddMinutes(-2) > DateTime.UtcNow) return;
        await ui.InvokeAsync(() => CaptureAsync(spDc, wantProfile)).Task.Unwrap();
    }

    async Task CaptureAsync(string spDc, bool wantProfile)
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

            AddSpDcCookie(web, spDc);

            var tokenTcs = new StringTcs(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientTcs = new StringTcs(TaskCreationOptions.RunContinuationsAsynchronously);
            var profileTcs = new StringTcs(TaskCreationOptions.RunContinuationsAsynchronously);

            web.WebResourceResponseReceived += async (_, e) =>
            {
                var uri = e.Request.Uri;

                if (wantProfile && uri.Contains("pathfinder") && !profileTcs.Task.IsCompleted
                    && e.Response.StatusCode == 200)
                {
                    try
                    {
                        using var body = await e.Response.GetContentAsync();
                        using var reader = new StreamReader(body);
                        using var doc = JsonDocument.Parse(await reader.ReadToEndAsync());

                        if (doc.RootElement.TryGetProperty("data", out var data)
                            && data.TryGetProperty("me", out var me)
                            && me.TryGetProperty("profile", out var profile)
                            && profile.TryGetProperty("name", out var name)
                            && name.GetString() is { Length: > 0 } profileName)
                            profileTcs.TrySetResult(profileName);
                    }
                    catch (Exception) { }
                    return;
                }

                var target = uri.Contains("/api/token") ? tokenTcs
                    : uri.Contains("/v1/clienttoken") ? clientTcs
                    : null;
                if (target is null || target.Task.IsCompleted || e.Response.StatusCode != 200) return;

                try
                {
                    using var stream = await e.Response.GetContentAsync();
                    using var reader = new StreamReader(stream);
                    target.TrySetResult(await reader.ReadToEndAsync());
                }
                catch (Exception) { }
            };

            web.Navigate(OpenUrl);

            string tokenJson;
            try { tokenJson = await tokenTcs.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException) { throw new SpotifyAuthException("Couldn't reach Spotify's web player (timeout)."); }

            string? clientJson = null;
            try { clientJson = await clientTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { }

            if (wantProfile)
            {
                try { ProfileName = await profileTcs.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
                catch (TimeoutException) { ProfileName = null; }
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
                if (doc.RootElement.TryGetProperty("granted_token", out var g)
                    && g.TryGetProperty("token", out var ct))
                    _clientToken = ct.GetString();
            }

            _userAgent = web.Settings.UserAgent;
        }
        finally
        {
            controller.Close();
        }
    }

    static void AddSpDcCookie(CoreWebView2 web, string spDc)
    {
        var cookie = web.CookieManager.CreateCookie("sp_dc", spDc, "." + "spotify" + ".com", "/");
        cookie.IsSecure = true;
        cookie.IsHttpOnly = true;
        cookie.SameSite = CoreWebView2CookieSameSiteKind.Lax;
        web.CookieManager.AddOrUpdateCookie(cookie);
    }

    static string StripBracketed(string text, char open, char close)
    {
        var result = text;
        while (true)
        {
            var start = result.IndexOf(open);
            if (0 > start) break;
            var end = result.IndexOf(close, start + 1);
            if (0 > end) break;
            result = result.Remove(start, end - start + 1);
        }
        return result;
    }

    static string CleanTitle(string raw)
    {
        var cleaned = StripBracketed(raw, '(', ')');
        cleaned = StripBracketed(cleaned, '[', ']');
        var dashIdx = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 2) cleaned = cleaned.Substring(0, dashIdx);
        return cleaned.Trim();
    }

    public async MatchTask FindTrackAsync(LocalTrack local, string spDc, Action<System.String> log, CancellationToken ct)
    {
        if (_searchCache.TryGetValue(local.Key, out var cached)) return cached;

        var primaryArtist = local.Artist
            .Split(",;&".ToCharArray(), StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? "";
        var cleanTitle = CleanTitle(local.Title);
        var query = string.IsNullOrWhiteSpace(primaryArtist) ? cleanTitle : $"{cleanTitle} {primaryArtist}";

        for (var attempt = 0; 2 > attempt; attempt++)
        {
            await EnsureTokenAsync(spDc, force: attempt > 0);

            var vars = JsonSerializer.Serialize(new
            {
                searchTerm = query,
                offset = 0,
                limit = 8,
                numberOfTopResults = 5,
                includeAudiobooks = false,
                includeArtistHasConcertsField = false,
                includePreReleases = false,
                includeLocalConcertsField = false
            });
            var ext = JsonSerializer.Serialize(new
            {
                persistedQuery = new { version = 1, sha256Hash = _searchHash }
            });
            var url = $"{PathfinderUrl}?operationName=searchDesktop&variables={Uri.EscapeDataString(vars)}&extensions={Uri.EscapeDataString(ext)}";

            using var req = SpclientRequest(url);
            req.Headers.TryAddWithoutValidation("Origin", "https://" + HostOpen);
            req.Headers.TryAddWithoutValidation("Referer", OpenUrl);

            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;

            if (res.IsSuccessStatusCode)
            {
                var json = await res.Content.ReadAsStringAsync(ct);
                var match = ParseBestMatch(json, local, cleanTitle, primaryArtist);
                if (match is not null) return RememberSearch(local.Key, match);
            }
            break;
        }

        try
        {
            var webJson = await ui.InvokeAsync(() => SearchViaWebViewAsync(spDc, query)).Task.Unwrap();
            if (!string.IsNullOrEmpty(webJson))
            {
                var match = ParseBestMatch(webJson, local, cleanTitle, primaryArtist);
                return RememberSearch(local.Key, match);
            }
        }
        catch (Exception ex)
        {
            log($"Web search fallback: {ex.Message}");
        }

        return null;
    }

    async Task<System.String?> SearchViaWebViewAsync(string spDc, string query)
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

            AddSpDcCookie(web, spDc);

            var searchTcs = new StringTcs(TaskCreationOptions.RunContinuationsAsynchronously);

            web.WebResourceResponseReceived += async (_, e) =>
            {
                var uri = e.Request.Uri;
                if (searchTcs.Task.IsCompleted || e.Response.StatusCode != 200) return;
                if (!uri.Contains("pathfinder")
                    || (!uri.Contains("searchDesktop") && !uri.Contains("searchTracks")))
                    return;

                try
                {
                    var hashMarker = "sha256Hash%22%3A%22";
                    var idx = uri.IndexOf(hashMarker, StringComparison.Ordinal);
                    if (idx > 0)
                    {
                        var start = idx + hashMarker.Length;
                        var end = uri.IndexOf("%22", start, StringComparison.Ordinal);
                        if (end > start) _searchHash = uri.Substring(start, end - start);
                    }

                    using var stream = await e.Response.GetContentAsync();
                    using var reader = new StreamReader(stream);
                    var body = await reader.ReadToEndAsync();
                    if (body.Contains("spotify:track:")) searchTcs.TrySetResult(body);
                }
                catch (Exception) { }
            };

            web.Navigate(OpenUrl + "search/" + Uri.EscapeDataString(query));

            try { return await searchTcs.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException) { return null; }
        }
        finally
        {
            controller.Close();
        }
    }

    static TrackMatch? ParseBestMatch(string json, LocalTrack local, string cleanTitle, string primaryArtist)
    {
        using var doc = JsonDocument.Parse(json);

        TrackMatch? best = null;
        var bestScore = int.MaxValue;

        void Walk(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("uri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String)
                {
                    var uri = uriProp.GetString() ?? "";
                    if (uri.StartsWith("spotify:track:", StringComparison.Ordinal))
                    {
                        var id = uri.Substring("spotify:track:".Length);

                        var name = el.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
                            ? np.GetString() ?? ""
                            : "";

                        var duration = 0;
                        if (el.TryGetProperty("duration", out var durObj)
                            && durObj.ValueKind == JsonValueKind.Object
                            && durObj.TryGetProperty("totalMilliseconds", out var tm)
                            && tm.ValueKind == JsonValueKind.Number)
                            duration = tm.GetInt32();

                        var artistMatches = false;
                        if (!string.IsNullOrEmpty(primaryArtist)
                            && el.TryGetProperty("artists", out var arObj)
                            && arObj.ValueKind == JsonValueKind.Object
                            && arObj.TryGetProperty("items", out var arItems)
                            && arItems.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var a in arItems.EnumerateArray())
                            {
                                var aName = "";
                                if (a.TryGetProperty("profile", out var prof)
                                    && prof.TryGetProperty("name", out var pn))
                                    aName = pn.GetString() ?? "";
                                else if (a.TryGetProperty("name", out var an))
                                    aName = an.GetString() ?? "";

                                if (!string.IsNullOrEmpty(aName)
                                    && (aName.Contains(primaryArtist, StringComparison.OrdinalIgnoreCase)
                                        || primaryArtist.Contains(aName, StringComparison.OrdinalIgnoreCase)))
                                {
                                    artistMatches = true;
                                    break;
                                }
                            }
                        }

                        string? cover = null;
                        if (el.TryGetProperty("albumOfTrack", out var alb)
                            && alb.ValueKind == JsonValueKind.Object
                            && alb.TryGetProperty("coverArt", out var ca)
                            && ca.ValueKind == JsonValueKind.Object
                            && ca.TryGetProperty("sources", out var srcs)
                            && srcs.ValueKind == JsonValueKind.Array)
                        {
                            cover = srcs.EnumerateArray()
                                .Select(s => (
                                    Url: s.TryGetProperty("url", out var u) ? u.GetString() : null,
                                    W: s.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number
                                        ? w.GetInt32()
                                        : 0))
                                .OrderBy(s => Math.Abs(s.W - 300))
                                .FirstOrDefault().Url;
                        }

                        var diff = local.DurationMs > 0 && duration > 0
                            ? Math.Abs(duration - local.DurationMs)
                            : 0;
                        var exactTitle = string.Equals(name.Trim(), local.Title.Trim(), StringComparison.OrdinalIgnoreCase);
                        var cleanMatch = string.Equals(CleanTitle(name), cleanTitle, StringComparison.OrdinalIgnoreCase);

                        var score = diff;
                        if (!exactTitle) score += cleanMatch ? 2000 : 15000;
                        if (!artistMatches && !string.IsNullOrEmpty(primaryArtist)) score += 10000;

                        if (bestScore > score)
                        {
                            bestScore = score;
                            best = new TrackMatch(id, cover);
                        }
                    }
                }

                foreach (var prop in el.EnumerateObject())
                    Walk(prop.Value);
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                    Walk(item);
            }
        }

        Walk(doc.RootElement);
        return best;
    }

    TrackMatch? RememberSearch(string key, TrackMatch? match)
    {
        if (_searchCache.Count > 300) _searchCache.Clear();
        _searchCache[key] = match;
        return match;
    }

    public async LinesTask GetAsync(string trackId, string spDc, Action<System.String> log, CancellationToken ct)
    {
        if (trackId.StartsWith("local:", StringComparison.Ordinal))
            return Array.Empty<LyricsStatus.Services.LyricLine>();
        if (_cache.TryGetValue(trackId, out var cached)) return cached;

        if (_blockedUntil > DateTime.UtcNow)
        {
            log("Still waiting for Spotify's lyrics limit, skipping this song.");
            return Array.Empty<LyricsStatus.Services.LyricLine>();
        }

        for (var attempt = 0; 2 > attempt; attempt++)
        {
            await EnsureTokenAsync(spDc, force: attempt > 0);

            using var req = SpclientRequest(string.Format(LyricsUrl, Uri.EscapeDataString(trackId)));
            using var res = await http.SendAsync(req, ct);

            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
            if (res.StatusCode == HttpStatusCode.NotFound)
                return Remember(trackId, Array.Empty<LyricsStatus.Services.LyricLine>());
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wait = Math.Max(RateLimitedException.WaitOf(res, 60), 5);
                _blockedUntil = DateTime.UtcNow.AddSeconds(wait);
                log($"Spotify: too many lyrics requests, skipping this song (waiting {wait:0} s).");
                return Array.Empty<LyricsStatus.Services.LyricLine>();
            }
            if (!res.IsSuccessStatusCode)
            {
                log($"Spotify answered {(int)res.StatusCode} when asking for the lyrics.");
                return Array.Empty<LyricsStatus.Services.LyricLine>();
            }

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("lyrics", out var lyrics)
                || !lyrics.TryGetProperty("syncType", out var sync)
                || sync.GetString() != "LINE_SYNCED")
                return Remember(trackId, Array.Empty<LyricsStatus.Services.LyricLine>());

            var lines = lyrics.GetProperty("lines").EnumerateArray()
                .Select(l => new LyricLine(
                    double.Parse(l.GetProperty("startTimeMs").GetString() ?? "0") / 1000.0,
                    (l.TryGetProperty("words", out var w) ? w.GetString() : "")?.Trim() ?? ""))
                .OrderBy(l => l.Time)
                .ToList();
            return Remember(trackId, lines);
        }

        return Array.Empty<LyricsStatus.Services.LyricLine>();
    }

    public async FeaturesTask GetFeaturesAsync(string trackId, string spDc, CancellationToken ct)
    {
        if (trackId.StartsWith("local:", StringComparison.Ordinal)) return TrackFeatures.Unknown;
        if (_features.TryGetValue(trackId, out var known)) return known;
        if (_blockedUntil > DateTime.UtcNow) return TrackFeatures.Unknown;

        for (var attempt = 0; 2 > attempt; attempt++)
        {
            await EnsureTokenAsync(spDc, force: attempt > 0);

            using var res = await http.SendAsync(SpclientRequest(string.Format(FeaturesUrl, Uri.EscapeDataString(trackId))), ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
            if (res.StatusCode == HttpStatusCode.NotFound) return _features[trackId] = TrackFeatures.Unknown;
            if (!res.IsSuccessStatusCode) return TrackFeatures.Unknown;

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.TryGetProperty("audio_features", out var list)
                && list.ValueKind == JsonValueKind.Array
                && list.GetArrayLength() > 0)
                root = list[0];

            double? Number(string name, double min, double max) =>
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
                    && v.ValueKind == JsonValueKind.Number && v.GetDouble() is var d && d >= min && max >= d
                        ? d
                        : null;

            var features = new TrackFeatures(
                Number("tempo", 30, 300),
                Number("energy", 0, 1),
                Number("danceability", 0, 1),
                Number("speechiness", 0, 1));

            if (_features.Count > 500) _features.Clear();
            return _features[trackId] = features;
        }

        return TrackFeatures.Unknown;
    }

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

    LinesList Remember(string id, LinesList lines)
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