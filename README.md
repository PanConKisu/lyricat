<p align="center">
  <img src="assets/icon.png" width="72" alt="">
</p>

<h1 align="center">Lyricat</h1>

<p align="center">Shows the lyrics of the song you're playing on Spotify as your <b>Discord custom status</b>, line by line, in real time.</p>

<p align="center">💜 Thanks to <a href="https://github.com/iZairyy">Zairyy</a> for the idea of using the Windows player instead of the Spotify API!</p>

- Synced lyrics straight from **Spotify** (the same ones you see in the app), or from **[LRCLIB](https://lrclib.net)** when Spotify has none.
- Follows the Spotify app on your PC through Windows, so it needs no Spotify Premium and no developer app.
- A small, fast app with a live preview of how your status looks on Discord.
- An update-speed slider that tells you how risky your choice is: **Safe**, **Questionable** or **Dangerous!**
- Your details are stored **encrypted in Windows Credential Manager**, never in plain text files.
- When you stop it, your usual status comes back.
- Mini player: previous, pause and next buttons, a timeline you can click, and Space to pause. Click the cover to open the song in Spotify.
- Lyrics early or late in just one song? Adjust that song with **−** and **+**, and Lyricat remembers it.
- Ninu, the cat on top of the player, can dance to the beat of whatever you're listening to. You can pet her, and she falls asleep when it's quiet.
- Tempo, energy, danceability and speechiness of the current song, with a little heart beating at the song's BPM.
- Can start with Windows and wait quietly in the tray, sharing your lyrics without opening anything.
- Updates are verified with SHA256 before they're installed, and only when you click Update.

> [!CAUTION]
> **Disclaimer.** Lyricat is an independent, unofficial project. It is **not affiliated with, endorsed by, or connected to Spotify or Discord** in any way. Spotify and Discord are trademarks of their respective owners.
>
> To work, it uses your **Discord user token** and **internal Spotify endpoints**, which goes against their terms of service and could get your accounts limited or banned.
>
> **You use this program entirely at your own risk.** The author takes no responsibility for any consequences that may come from using it.
>
> The app never grabs your credentials by itself: you paste them in, and they're only ever sent to Discord and Spotify (LRCLIB only gets the song's title, artist and length). Never share your token with anyone.

## Requirements

- Windows 10 (up to date) or Windows 11, 64-bit
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) — if it's missing, Windows offers to install it the first time you open the app
- Microsoft Edge WebView2 Runtime (already included in Windows 11 and up-to-date Windows 10)
- The Spotify app playing on the same PC (music playing on your phone or a speaker isn't followed)

## Install

Grab one of these from the [latest release](../../releases/latest):

- **`Lyricat-Setup.exe`** (installer): installs Lyricat for your user only (no admin needed), adds it to the Start menu and can start it with Windows. It shows up in *Installed apps* so you can uninstall it like any other program.
- **`Lyricat.exe`** (portable): a single file you can keep anywhere and just open. You can still turn on *Start with Windows* in *Settings*.

Both update themselves the same way: when a new version is out you get a notification, and if you accept, Lyricat downloads it, closes and opens again just like it was. You can also skip a version. Closing the window keeps Lyricat in the tray (next to the clock); right-click its icon and choose *Quit* to close it for real.

Both files are built by GitHub Actions straight from this code ([see the workflow](.github/workflows/release.yml)), and every release ships their SHA256 checksums so you can verify them.

> **Windows SmartScreen warns you?** The app isn't code-signed (certificates are expensive for a hobby project). Click *More info → Run anyway*, or build it yourself (below).

## Set up your accounts

Open the **Accounts** page and fill in these two things (hover the **?** next to each one to see where to find it):

| Detail | What it's for |
|---|---|
| Discord token | Changing your custom status |
| Spotify `sp_dc` cookie | Finding the song and reading its lyrics |

Then turn on **Sharing** (bottom left).

## Settings

| Setting | Default | What it does |
|---|---|---|
| Lyrics update speed | `4 s` | Minimum time between status changes (Safe ≥ 4 s, Questionable 2–4 s, Dangerous! < 2 s) |
| Status format | `{line}` | Variables: `{line}`, `{title}`, `{artist}` |
| Emoji | *(empty)* | Emoji shown before your status |
| When a song has no lyrics | `meow` | Also shown before the singing starts |
| Instrumental parts | `♪` | Shown during the parts of a song without lyrics. Empty = blank status |
| When Spotify is paused | *(empty)* | Empty = your usual status comes back. Variables: `{title}`, `{artist}` |
| Lyrics offset | `+0.3 s` | Fixes lyrics running early or late in every song (each song also has its own, in *Now playing*) |
| Search extra lyrics on LRCLIB | On | Looks the song up on LRCLIB when Spotify has no synced lyrics for it |
| Join fast lines | Off | Lines that go by faster than your update speed are sent together, two or three at a time, joined by a separator (`-` by default) |
| Stop if Discord rate-limits me | On | Stops at the first 429 |
| Check for updates automatically | On | When Lyricat opens and every 6 hours; nothing installs without your click |
| Start with Windows | Off | Opens Lyricat in the tray when you sign in |
| Start sharing right away | On | When it starts with Windows, it starts sharing on its own |
| Who peeks over the card | Ninu by Dracani | Ninu by Dracani or Ninu Concept |
| Ninu dances to the music | On | Ninu by Dracani moves her ears to the beat, and her head and paws too on high-energy songs |
| Fastest dance | `160 BPM` | Songs faster than this are danced at half speed (the BPM heart keeps the real tempo) |
| Match the album cover | Off | The *Now playing* card takes its color from the cover |
| Reduce motion | Off | Stops the BPM heart and the sliding bars (Ninu's dance has its own switch) |

Settings save and apply instantly, even while it's running. They live in `%APPDATA%\Kiisum!\Lyricat`.

## How it works

1. **Windows' media controls** say which song is playing, when it's paused, how far in you are and what its cover looks like. The official Spotify API isn't used.
2. A hidden, private **WebView2** (the Edge engine built into Windows) opens `open.spotify.com` with your `sp_dc` cookie to get the web player's token, which is used to look the song up by title and artist and fetch its **synced lyrics**. Nothing from it is saved to disk.
   If Spotify has no synced lyrics for it, they're looked up on **LRCLIB** (you can turn this off in *Settings*).
3. Every few seconds, the current line becomes your **Discord custom status**.
4. For the dance, the song's tempo comes from Spotify and the exact beat from the sound your PC is playing (Windows loopback, like a music visualizer). Nothing is recorded or saved.

## Troubleshooting

- **"Invalid Discord token (401)"**: your token expired (for example, you changed your password). Paste a new one in *Accounts*.
- **"Spotify returned an anonymous token"**: your `sp_dc` cookie expired or is wrong. Copy it again.
- **"Stopped: Discord answered 429"**: you were changing your status too fast. Wait a bit and move the slider towards *Safe*.
- **"Spotify answered 429"**: Spotify wants fewer requests. Lyricat waits as long as it asks and goes on by itself.
- **It always says "meow"**: that song has no synced lyrics on Spotify or LRCLIB.

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
dotnet publish src/Lyricat/Lyricat.csproj -c Release -o publish
```

## Releasing a new version (for maintainers)

```
git tag v3.9.1
git push origin v3.9.1
```

GitHub Actions builds the `.exe` and the installer (with [Inno Setup](https://jrsoftware.org/isinfo.php), script in [`installer/`](installer/Lyricat.iss)), tests both and creates the release with their checksums. Anyone using the app sees the update button next time they open it.

## Credits

- **Ninu by Dracani** was drawn by [Dracani](https://linktr.ee/Dracani). Thank you so much!

## License

The code is under the [MIT license](LICENSE).

The artwork in `assets/` (Ninu and the star icon) is **not** covered by it: it belongs to its authors and is used with permission. Please don't reuse it outside Lyricat.
