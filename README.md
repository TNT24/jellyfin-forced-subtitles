<p align="center">
  <img src="assets/logo.png" width="320" alt="Forced Subtitles logo">
</p>

<h1 align="center">Forced Subtitles for Jellyfin</h1>

<p align="center">
  Automatically fills in missing <b>forced</b> and <b>foreign-language</b> subtitles from OpenSubtitles.com,
  so you never miss a line of dialogue.
</p>

<p align="center">
  <a href="https://github.com/TNT24/jellyfin-forced-subtitles/releases/latest"><img src="https://img.shields.io/github/v/release/TNT24/jellyfin-forced-subtitles?label=release" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Jellyfin-12.x%20%7C%2010.11.x-00a4dc" alt="Jellyfin 12.x and 10.11.x">
  <img src="https://img.shields.io/badge/subtitles-OpenSubtitles.com-2c3e50" alt="OpenSubtitles.com">
</p>

---

## Why?

You're watching an English film and a character suddenly speaks Russian, Klingon or Elvish. On the disc those lines
come with **forced subtitles**: a small track that only shows the foreign dialogue. Rips and downloads often lose it,
and Jellyfin's subtitle search doesn't make it easy to find.

This plugin goes through your library, works out what each video is missing, and fetches exactly that:

| Your video | What the plugin does |
|---|---|
| Audio in your language, **no forced subtitle** | Downloads a **forced** subtitle (foreign lines only), **if OpenSubtitles has one**. It never falls back to a full subtitle you didn't ask for. |
| Audio in **another language**, no subtitle in your language | Downloads a **full** subtitle in your language (can be turned off). |
| Already has the right subtitle, embedded or external | Does nothing and makes no API calls. |

## Features

- **Checks locally first.** It reads the existing audio and subtitle tracks, so videos that are already covered never touch the API.
- **Smart matching.** Exact file-hash matches come first. Otherwise it compares the source (BluRay, WEB...), cut, release group and frame rate, and skips subtitles that clearly belong to a different version. Machine translations are skipped.
- **Handles several versions of a film.** Each version Jellyfin groups together (e.g. theatrical and extended) is checked and matched on its own.
- **Wrong subtitle? Try another.** One click deletes a subtitle that doesn't line up, remembers not to use it again and looks for a different one.
- **Find a better one.** Another click looks for a better subtitle than the one a video has, and keeps the current one unless it finds one.
- **Runs by itself.** It runs as a daily scheduled task, and checks new videos a couple of minutes after Jellyfin adds them (library scans, real-time monitoring and Sonarr/Radarr imports). There's also a **Run now** button.
- **Remembers results.** Nothing is downloaded twice, and titles with no forced subtitle aren't searched again until a set number of days has passed. New episodes and films are the exception: subtitles often appear in the days after release, so for the first two weeks they're searched again daily.
- **Search again on demand.** Type a show or movie name, pick it from the drop-down (and a season, if you like) and search for it again straight away.
- **Keeps media folders clean.** Subtitles go to Jellyfin's metadata folder by default, or next to the video if you prefer.
- **Discord notifications (optional).** Add a webhook URL and each run posts the subtitles it downloaded. You're also told when the OpenSubtitles login stops working or the daily download limit runs out.
- **Adds a manual search source.** Jellyfin's *Edit subtitles → Search* dialog gets an **OpenSubtitles (Forced aware)** source, with forced results tagged `[FORCED]`.
- **Reuses your login.** It can use the account you already set up in the official OpenSubtitles plugin.

---

## Installation

### From the plugin repository (recommended)

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and click **+**.
2. Add the repository:
   - **Name:** `Forced Subtitles`
   - **URL:**
     ```
     https://raw.githubusercontent.com/TNT24/jellyfin-forced-subtitles/main/manifest.json
     ```
3. Go to **Catalog**, find **Forced Subtitles** under *Subtitles*, and click **Install**.
4. **Restart Jellyfin.**

Jellyfin picks the build that matches your server version, and new releases appear in the catalog as updates.

### Manual install

1. Download the zip for your server from the [latest release](https://github.com/TNT24/jellyfin-forced-subtitles/releases/latest):
   - `..._jellyfin-12.zip` for Jellyfin **12.x**
   - `..._jellyfin-10.11.zip` for Jellyfin **10.11.x**

   Your server version is shown under *Dashboard → General*.
2. Extract it into your Jellyfin plugins folder, and delete any older `ForcedSubtitles_*` folder:

   | Platform | Plugins folder |
   |---|---|
   | Windows | `%ProgramData%\Jellyfin\Server\plugins\` |
   | Linux | `/var/lib/jellyfin/plugins/` |
   | Docker | `/config/plugins/` |
3. Restart Jellyfin.

---

## Getting started

1. **Get an OpenSubtitles API key.** It's free: sign in at [opensubtitles.com](https://www.opensubtitles.com), go to
   *Profile → API consumers*, create a consumer and copy the key.
2. Open **Forced Subtitles** from the Jellyfin sidebar, or from *Dashboard → Plugins*.
3. Paste the key under **Advanced**. Enter your OpenSubtitles **username and password**, or leave them blank to reuse
   the official OpenSubtitles plugin's login.
4. Click **Test connection**. It confirms the login works and shows how many downloads you have left today.
5. Choose your libraries and click **Run now**, or wait for the nightly run.

## Settings

| Setting | Default | What it does |
|---|---|---|
| Subtitle language | `eng` | The language you want subtitles in (ISO 639-2). |
| Libraries | All movie and TV libraries | Which libraries to check. |
| Movies / TV episodes | Both on | Which kinds of video to check. |
| Full subtitles for foreign audio | On | Fetch a full subtitle when the audio isn't in your language. |
| Where to save | Metadata folder | Jellyfin's metadata folder, next to the video, or each library's own setting. |
| Check new videos as soon as they're added | On | Check videos a couple of minutes after Jellyfin adds them, in the background: after a library scan, real-time monitoring or a Sonarr/Radarr import. |
| Check and correct timing automatically | On | Compares subtitles with the tracks inside the video. Early, late or wrong-speed ones are corrected; ones made for a different cut stay until a replacement is found. |
| ...also for files this plugin didn't download | On | Does the same for subtitle files that were already there. A copy is kept first. |
| Require hash match | Off | Only accept subtitles made for your exact file. |
| When there is no exact match | Balanced | **Balanced** needs the same source or release group; the same frame rate is only enough if the timing can be confirmed. **Strict** needs the same source or release group. Both skip a different source, cut or playback speed. **Loose** takes the best available, even if it may not line up. |
| Replace subtitles of recent videos | On | For videos added or released in the last two weeks, keep looking daily for a subtitle made for the exact file and swap it in. Uses one download each, after videos with no subtitle have had theirs. Subtitle files you have edited are left alone. |
| Skip machine translations | On | Ignore AI or machine-translated subtitles. |
| Re-search after (days) | 14 | How long to wait before searching again for a video where nothing was found. Videos added or released in the last two weeks are searched again daily. |
| Max downloads per run | 20 | Stops each run at this many downloads. Keep it at or below your daily allowance. |

The **Results** panel lists what was found, what was downloaded and what wasn't available, with **Run now**,
**Refresh** and **Forget history** buttons. Each row also lists the subtitle tracks inside the video. Narrow the list by name or by result, such as **May not fit**, or click one of the counts at the top. The account box at the top also shows when the daily download limit is
used up and when it renews.

**Search again** searches OpenSubtitles for one show, season or movie straight away, without waiting for the
re-search period. Start typing a name, pick it from the drop-down, choose a season (or leave *All seasons*) and click
**Search again**. Each row in the Results panel also has its own **Search again** button. Subtitles the plugin already
downloaded, and any the video already had, are kept; use **Find better** or **Wrong subtitle** to replace one. If a check is already running, the search starts as soon as it finishes.

The **Log** panel shows what the plugin has done since Jellyfin last started: each run, each download and where it was
saved, and anything that went wrong. Everything in it also goes to Jellyfin's server log (Dashboard → **Logs**,
search for `ForcedSubtitles`), which keeps the full history.

## Good to know

**Where do subtitles go?**
Jellyfin only picks up external subtitles that sit right next to the video or in its metadata folder. A subfolder
like `Movie/subtitles/` won't work. The default (metadata folder) leaves your media untouched. Pick **next to the
video** if other players such as VLC or Plex need the files too. If a media folder is read-only (for example a Docker
`:ro` mount), the plugin saves to the metadata folder instead and says so in the log. Files are named
`<video>.eng.forced.srt`, or `<video>.eng.srt` for full subtitles.

**How does it decide what's missing?**
A subtitle counts as forced if its forced flag is set, or if its title or filename contains "forced" or "foreign".
The **default audio track** decides between forced and full. Audio marked as unknown (`und`) is treated as your
language.

**A subtitle doesn't line up. What can I do?**
Press **Wrong subtitle** next to it in the Results panel. The plugin deletes it, remembers not to use it for that video
again and looks for another. **Forget history** also forgets which subtitles were marked wrong.

This also works for subtitle files that came from somewhere else. Type the film's name in the filter, or choose
**Already had**, to list them. The plugin asks before deleting one of these, and keeps a copy in
`plugins/configurations/ForcedSubtitles/backup`. If a search
finds the same subtitle again, it is recognised by its timing and skipped, though checking it uses one download. If
there is no button, the subtitle is inside the video file and can't be removed.

**What is the difference between Find better and Wrong subtitle?**
**Wrong subtitle** deletes the current subtitle straight away. **Find better** keeps it unless something better turns up:
a subtitle made for your exact file or, if the timing of the current one can't be confirmed, one whose timing can. If the
current one clearly doesn't fit, any good match replaces it. A copy of the old file goes in the backup folder. It can use up
to three of the day's downloads, and the **Log** panel says what happened.

**How does the automatic timing check work?**
Most videos have at least one subtitle track inside them, in any language, and those are in sync. The plugin compares
when lines start. If a subtitle is off by a steady amount, or runs at PAL speed, its times are corrected. If its two
halves are off by different amounts, it belongs to a different cut: it is listed under **May not fit** and stays
until a replacement has been downloaded and checked. A copy of the old file goes in the backup folder. Existing subtitles are checked by the
daily run, 40 at a time, because the first check of a video reads the whole file; **Search again** checks one straight
away. It can't judge a video with no usable tracks, or a subtitle with very few lines or nothing in common with the
tracks. Those are left alone unless they run on after the video ends.

Matching works best when file names keep the release details, such as `Film (2001) Bluray-1080p.mkv`. With a plain
`Film (2001).mkv` the plugin looks at the folder name, then at the tracks inside the file: TrueHD, DTS-HD or PGS
subtitles mean BluRay, DVD picture subtitles mean DVD, and E-AC3 audio probably means WEB. Resolution isn't used, since
1080p can be any of them. A subtitle that carries on after the video has
ended is skipped and the next best one tried, up to three per video; each try uses one of the day's downloads.

**Can it check subtitles I already have?**
Yes: **Re-check existing subtitles** in the Results panel compares them with the current matching rules and lists any that
may not fit at the top, with the reason. It deletes nothing and uses no downloads, so you decide which to replace with
**Wrong subtitle**. Subtitles the plugin has no download record for are only checked against the video's length.

**Why does it say "None available" so often?**
That's normal. Many films have no forced subtitle uploaded, and many have the foreign lines burned into the picture,
so no forced subtitle is needed.

**Download limits**
OpenSubtitles limits how many subtitles each account can download a day; **Test connection** shows your allowance.
The official OpenSubtitles plugin uses the same allowance if it's logged in with the same account. Searches don't
count. When the allowance runs out, the run stops straight away, and later runs (including the ones after library
scans) are skipped until OpenSubtitles says it has renewed. Jellyfin's activity log (Dashboard → **Activity**) gets an
entry when that happens, and another when downloads resume: about five minutes after the renewal the plugin starts a
check by itself and picks up where it left off. This survives a server restart.

**What if something fails?**
The video is marked as an error in the Results panel and tried again after a day, so a problem that won't go away
doesn't cost a search every run. If you delete a subtitle the plugin downloaded, it fetches it again on the next run.

**Do updates keep my settings?**
Yes. Jellyfin stores the plugin's settings (API key, username, password and everything else) and its history outside
the plugin's own folder, so updating or reinstalling the plugin keeps them.

**Deleted and re-added an item?**
Subtitles in the metadata folder belong to Jellyfin's database entry for that item, so they're removed with it. The
plugin downloads them again on its next run.

---

## Building from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```sh
sh package.sh                 # builds both Jellyfin 12 and 10.11 versions into dist/
dotnet test tests/Jellyfin.Plugin.ForcedSubtitles.Tests
dotnet build Jellyfin.Plugin.ForcedSubtitles -p:JellyfinTarget=10.11   # one target only (default: 12)
```

**Built-in API key (optional).** Put your key in `opensubtitles-api-key.txt` (it's git-ignored) or set
`OPENSUBTITLES_API_KEY` before you run `package.sh`. The key is then compiled into the DLL, so users only need a
username and password. Don't publish builds made this way, because anyone could pull the key out of the DLL. The
releases on this repo are built without a key.

### Publishing a release

1. Bump `BASE_VERSION` and `CHANGELOG` in `package.sh` (and `version` in `build.yaml`), then run `sh package.sh`.
   Builds get `<base>.12` for Jellyfin 12 and `<base>.11` for 10.11, so a Jellyfin 12 server always picks its own
   build.
2. Add a new entry to the `versions` list in `manifest.json` for each zip, with the new `version`, `sourceUrl` and
   `checksum` (`md5sum dist/*/*.zip`). Put the newest entries first, with the Jellyfin 12 entry above the 10.11 one.
3. Create the GitHub release and attach both zips:
   ```sh
   gh release create v<version> dist/jellyfin-12/*.zip dist/jellyfin-10.11/*.zip
   ```
4. Commit and push `manifest.json`. Jellyfin servers will see the update.

## Credits

Subtitles are provided by [OpenSubtitles.com](https://www.opensubtitles.com). This plugin is not affiliated with
OpenSubtitles or the Jellyfin project.
