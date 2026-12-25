using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace LyricsStatus.Services;

public sealed record Release(string Tag, Version Version, string ExeUrl, string? ChecksumUrl, string PageUrl);

public sealed record UpdateStatus(Release? Newer, int Behind);

public static class Updater
{
    public const string Repo = "PanConKisu/lyricat";
    const string ExeName = "Lyricat.exe";
    public const string UpdatedFlag = "--updated";
    public const string ShareFlag = "--share";
    public const string InstallerId = "{1663F824-1D7F-4ADC-8F2D-BDFD697D6A74}";

    public static Version Current =>
        Assembly.GetEntryAssembly()?.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new(0, 0, 0);

    public static string RepoUrl => $"https://github.com/{Repo}";

    public static async Task<UpdateStatus?> CheckAsync(HttpClient http, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases?per_page=100");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));

            var behind = 0;
            Release? newest = null;
            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
                var tag = release.GetProperty("tag_name").GetString() ?? "";
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version) || version <= Current) continue;
                behind++;
                if (newest is not null && version <= newest.Version) continue;

                string? exe = null, sum = null;
                foreach (var asset in release.GetProperty("assets").EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString();
                    var url = asset.GetProperty("browser_download_url").GetString();
                    if (name == ExeName) exe = url;
                    else if (name == ExeName + ".sha256") sum = url;
                }
                if (exe is not null)
                    newest = new Release(tag, version, exe, sum, release.GetProperty("html_url").GetString() ?? RepoUrl);
            }
            return new UpdateStatus(newest, behind);
        }
        catch (Exception) { return null; }
    }

    static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the running .exe.");

    // Downloads next to the running .exe and verifies it. Nothing is replaced until Apply.
    public static async Task DownloadAsync(HttpClient http, Release release, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (release.ChecksumUrl is null)
            throw new InvalidOperationException("This release has no checksum, so it can't be verified. Download it from GitHub instead.");
        var expected = (await http.GetStringAsync(release.ChecksumUrl, ct)).Split(' ', '\t', '\n')[0].Trim();

        var fresh = ExePath + ".new";
        try
        {
            string actual;
            using (var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var res = await http.GetAsync(release.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? 0;
                await using var input = await res.Content.ReadAsStreamAsync(ct);
                await using var output = File.Create(fresh);
                var buffer = new byte[1 << 16];
                long done = 0;
                while (true)
                {
                    // Slow connections are fine; only a download that stops moving is given up on.
                    stalled.CancelAfter(TimeSpan.FromSeconds(30));
                    var read = await input.ReadAsync(buffer, stalled.Token);
                    if (read == 0) break;
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0) progress?.Report((double)done / total);
                }
                actual = Convert.ToHexString(hash.GetHashAndReset());
            }
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The download doesn't match its checksum, so it was NOT installed.");
        }
        catch (Exception e)
        {
            try { File.Delete(fresh); } catch (Exception) { }
            if (e is OperationCanceledException && !ct.IsCancellationRequested)
                throw new InvalidOperationException("The download stopped halfway. Try again in a bit.");
            throw;
        }
    }

    public static void Apply(Release release, bool inTray, bool sharing)
    {
        var exe = ExePath;
        var old = exe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        try { File.Move(exe + ".new", exe); }
        catch (Exception)
        {
            File.Move(old, exe);
            throw;
        }
        MarkInstalledVersion(release.Version);
        var args = UpdatedFlag + (inTray ? $" {AutoStart.Flag}" : "") + (sharing ? $" {ShareFlag}" : "");
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });
    }

    // Installed copies show their version in "Installed apps"; keep it right after updating in place.
    static void MarkInstalledVersion(Version version)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{InstallerId}_is1", writable: true);
            key?.SetValue("DisplayVersion", version.ToString());
        }
        catch (Exception) { }
    }

    public static void CleanupOld()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && File.Exists(exe + ".old")) File.Delete(exe + ".old");
        }
        catch (Exception) { }
    }
}
