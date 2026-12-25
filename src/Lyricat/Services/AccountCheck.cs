using System;
using System.Net.Http;
using System.Threading.Tasks;

namespace LyricsStatus.Services;

public sealed record CheckResult(bool Ok, string? Alias, string? Error, DiscordUser? Discord = null);

public static class AccountCheck
{
    public static async Task<CheckResult> DiscordAsync(HttpClient http, string token)
    {
        try
        {
            var me = await new DiscordClient(http, token).GetMeAsync();
            return new(true, me.DisplayName, null, me);
        }
        catch (DiscordAuthException) { return new(false, null, "An invalid token was provided."); }
        catch (Exception) { return new(false, null, "Couldn't reach Discord to check it."); }
    }

    public static async Task<CheckResult> SpotifyCookieAsync(SpotifyLyrics spotify, string spDc)
    {
        try
        {
            await spotify.EnsureTokenAsync(spDc, force: true, wantProfile: true);
            return new(true, spotify.ProfileName, null);
        }
        catch (SpotifyAuthException e) when (e.Message.Contains("anonymous"))
        {
            return new(false, null, "An invalid cookie was provided.");
        }
        catch (Exception) { return new(false, null, "Couldn't reach Spotify to check it."); }
    }
}
