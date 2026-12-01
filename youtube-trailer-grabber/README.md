<div align="center">

# 🎬 YouTube Trailer Grabber

**A Jellyfin plugin that finds each movie's trailer on YouTube and saves it as a local trailer.**

![Jellyfin](https://img.shields.io/badge/Jellyfin-12.1-00A4DC?logo=jellyfin&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![yt-dlp](https://img.shields.io/badge/yt--dlp-required-FF0000)
![License](https://img.shields.io/badge/license-GPL--3.0-blue)

</div>

Choose your movie libraries, set when it may run and how fast, and the plugin works through every movie without a trailer, quietly in the background. It picks the right video, checks the download, and saves it where Jellyfin plays it as a trailer on every client, including ones that can't play online trailers. Everything is managed from the Jellyfin dashboard.

> Unofficial community plugin. Not affiliated with or endorsed by Jellyfin, YouTube or yt-dlp. Download only what you're allowed to.

## ✨ Highlights

- **Finds the right video**: the trailer link already in your metadata first, then a scored YouTube search that skips reactions, reviews, fan-made and sequel trailers.
- **Saved the way Jellyfin reads it**: `Movie (Year)/trailers/` or `Movie (Year)-trailer.mp4`, from 360p up to 8K or best, H.264 preferred for devices that need it.
- **Live queue**: see the YouTube link being grabbed, reorder, stop; a **Not found** tab lets you paste your own link, use the closest match or search again.
- **Stays out of the way**: weekday time windows, days off, speed presets, and no downloading while anyone is watching.
- **Gentle on YouTube**: pauses itself when YouTube pushes back, with an optional sign-in saved by the included cookie-saver extension.
- **Safe by default**: your movie files are never touched, replaced or removed trailers are held so you can undo, and every action is in History with its reason.

## 📦 Install

1. In Jellyfin open **Dashboard → Plugins → Repositories → +**.
2. Name: `YouTube Trailer Grabber`
3. URL: the **Raw** address of this repository's `manifest.json` (open `manifest.json` above, press **Raw**, copy the address from your browser).
4. Open **Catalog**, install **YouTube Trailer Grabber**, then restart Jellyfin.
5. Open **YouTube Trailer Grabber** in the dashboard sidebar.

**Requirements:** Jellyfin 12.1, plus yt-dlp and a JavaScript runtime (nodejs) on the server (not bundled; ffmpeg comes with Jellyfin).

<details>
<summary><b>🧰 Set up yt-dlp on your server (Ubuntu/Debian)</b></summary>

1. **Install it** on the Jellyfin server:
   ```bash
   sudo apt update
   sudo apt install yt-dlp nodejs
   ```
2. **Check the versions:** YouTube needs yt-dlp **2025.11.12 or newer** and Node **22 or newer** (Deno or QuickJS also work). `yt-dlp --version` and `node --version` show them; Tools → Programs shows them too and warns when one is too old. Older Ubuntu releases ship an older yt-dlp.
3. **The YouTube solver:** yt-dlp needs a small "challenge solver" script that most apt installs don't include, so the plugin lets yt-dlp fetch it from yt-dlp's own GitHub (Tools → "Let yt-dlp fetch its YouTube solver").
4. **Let Jellyfin's user write to your movie folders.** Trailers are saved next to the movies, so the service user (normally `jellyfin`) needs write access. Quick test:
   ```bash
   sudo -u jellyfin touch /path/to/your/movies/test.tmp && sudo rm /path/to/your/movies/test.tmp
   ```
   If that errors, fix the folder permissions or group first.

> Running Jellyfin in Docker? yt-dlp and the JavaScript runtime have to exist inside that container. Use an image or mod that includes them, since packages installed by hand are lost when the container is rebuilt.

</details>

## 🚀 Quick start

1. **Tools → Programs**: confirm yt-dlp, the JavaScript runtime, ffmpeg and ffprobe all show ✓. If not, enter the full path (for example `/usr/bin/yt-dlp`).
2. **Trailer settings → Trailers**: tick your movie libraries, choose where trailers go and the quality, then press **Save**.
3. **Tools → Test search**: pick a movie and press **Search YouTube** to see which video it would get, without downloading.
4. **Movies**: press **Grab** on one movie, watch it in **Status → Queue**, then check **History** and play the trailer.
5. **Status**: once you're happy, tick **Grab trailers automatically** and press **Save** to let it work through the rest on your schedule.

## 📖 More detail

<details>
<summary><b>🎬 Grabbing: what you can choose</b></summary>

- **Automatic runs**: every 6 or 12 hours, daily, every 2 days or weekly, each run grabbing up to the "trailers per run" limit, newest movies first.
- **By hand**: **Grab**, **Replace**, **Remove** or **Skip** any movie on the Movies tab, or **Pick video…** to paste the YouTube link you want.
- **Where it goes**: a `trailers` folder inside the movie's folder (`Movie (Year)/trailers/Movie (Year) - Trailer.mp4`), or `Movie (Year)-trailer.mp4` next to the movie. Movies sharing one folder always get the `-trailer` name, since a `trailers` folder there can't belong to one movie.
- **Quality**: best available, or a cap of 4320p (8K), 2160p, 1440p, 1080p, 720p, 480p or 360p.
- **Video format**: any (best picture), prefer H.264 (plays everywhere, falls back above 1080p), or H.264 only (capped at 1080p, which is all YouTube offers in H.264).
- **File type**: MP4 or MKV.
- **Never repeat work**: a movie that already has any trailer (yours or another tool's) is left alone unless you press Replace.

</details>

<details>
<summary><b>🔎 How the right video is chosen</b></summary>

1. If the movie's metadata (for example from TMDb) has a YouTube trailer link, that video is checked first.
2. Otherwise YouTube is searched for `Name Year official trailer` (the search words can be changed).
3. Each result gets a score: how much of the movie's name is in the title, whether it says "trailer" or "official", whether it names the right year, and its length. Titles with a blocked word (reaction, review, fan made, clip and more) are left out, and so are titles naming a part number the movie doesn't have.
4. The best result above the strictness level is downloaded. If nothing is good enough the movie goes to the **Not found** tab and is searched again after the retry time.

**Tools → Test search** shows every video looked at, its score and why anything was left out.

</details>

<details>
<summary><b>📋 Queue and Not found</b></summary>

- **Status → Queue** shows what is downloading now with its progress and the **YouTube link being grabbed**, then every Grab waiting in order with the link it will use (yours, the metadata link it tries first, or "found by a search"), then the automatic run with its next movies.
- Reorder with **Top / ▲ / ▼**, tick rows and **Remove selected**, **Stop** the current download or **Stop automatic run**. Stopping isn't recorded as a failure.
- The **Not found** tab lists every movie with no good match or a failed download: the reason, how many tries, and when it's searched again. Paste a YouTube link and **Grab this link**, **Use this video** (the closest match found), **Recheck now** or **Skip**; **Recheck selected** and **Recheck all** work in bulk.

</details>

<details>
<summary><b>⏰ Scheduling and streaming</b></summary>

- **Time windows**: one or more per weekday (for example every night 01:00–07:00; a window that ends earlier than it starts runs past midnight). When a window closes mid-download, either let that trailer finish or stop it and redo it next window.
- **Days when nothing runs**: date ranges with no automatic runs (holidays, travel).
- Time windows only limit automatic runs; **Grab** buttons and **Run now** work any time.
- **While someone is watching**: nothing downloads while anyone is playing something in Jellyfin; a download in progress stops and is redone once they stop. Paused playback and music can be counted or ignored. This covers automatic runs and Grab buttons alike.
- **Speed**: Gentle (a trailer every 2 minutes, 15 per run, 3 MB/s), Normal, Fast, or Custom (wait between trailers, trailers per run, speed cap, pause between requests).
- **YouTube pushback**: on "Sign in to confirm you're not a bot" or "too many requests", automatic runs pause for 6 hours, doubling each time it happens again (up to 48 hours).

</details>

<details>
<summary><b>🔐 YouTube sign-in</b></summary>

Trailers are public, so a sign-in is optional. It helps when YouTube asks to confirm you're not a bot, or for age-restricted trailers. YouTube doesn't let download tools sign in with a username and password, so the sign-in is a **cookies export** from your browser:

1. Load the **YouTube Cookie Saver** extension from the [`cookie-extension`](cookie-extension) folder (Chrome, Edge or Brave: `chrome://extensions` → Developer mode → **Load unpacked**), and turn on **Allow in Incognito**.
2. Open a private window, sign in to YouTube there (a spare account is safest) and stay on youtube.com.
3. Click the extension, press **Save cookies.txt**, then close the private window without signing out.
4. In **Trailer settings → YouTube sign-in** press **Upload cookies.txt…**, tick **Use the saved sign-in** and press **Save**.
5. **Tools → Test sign-in** checks that YouTube accepts it.

The sign-in is stored in a file only the Jellyfin user can read. It is never written to the plugin's settings, never shown again, and only ever sent to YouTube.

</details>

<details>
<summary><b>🛡️ How your files are protected</b></summary>

- **Movie files are never changed, moved or deleted.** Before any trailer is moved away the plugin checks that it exists, is a video, is not the movie or one of its versions, and is a trailer of that movie by Jellyfin's rules.
- **Download, then check, then save:** each download goes into a hidden `.ytg-tmp` folder on the same drive, is checked with ffprobe (picture, sound and length), and is only then moved into place.
- **Replace** saves the new trailer only after it passes the check; the old one moves into a hidden `.ytg-held` folder (with `.ignore` files and a `.held` ending so Jellyfin never lists it). If saving fails, the old one is put back.
- **Held trailers** can be restored from **Status → Held trailers** until the keep time (14 days by default) runs out.
- **Free space:** nothing downloads when the drive is nearly full.
- **History** records every action with its reason.

</details>

<details>
<summary><b>🔎 What happens when...</b></summary>

| Situation | What the plugin does |
|---|---|
| No video is a good enough match | Moves the movie to **Not found** with the closest video, and searches again after the retry time. |
| The download fails or doesn't pass the check | Deletes it, records the reason, and tries again later (sooner the first times). |
| Someone starts watching mid-download | Stops the download and redoes it once they stop (if "Don't download while someone is watching" is on). Never counts as a failure. |
| The time window closes mid-download | Finishes that trailer, or stops it and redoes it next window, as you chose. |
| YouTube asks to slow down or confirm you're not a bot | Pauses automatic runs for 6 hours (longer if it repeats) and says so in History. |
| The movie already has a trailer | Leaves it alone unless you press Replace. |
| The movie shares a folder with other movies | Saves `Movie-trailer.ext` next to it instead of using a `trailers` folder. |
| Jellyfin or the server restarts mid-download | Unfinished downloads are removed at the next start; the movie is tried again. |
| The disk is nearly full | Doesn't download. |
| You Stop it from the queue | The partial file is deleted; it's listed as skipped, not failed. |

</details>

<details>
<summary><b>🧭 The plugin page, tab by tab</b></summary>

Six tabs. Longer tabs are split into sections that fold open and closed.

| Tab | What it's for |
|---|---|
| **Status** | On/off switch for automatic grabbing, Run now and Stop, what is downloading now, next run. **Queue**: what is downloading (with the YouTube link) and everything waiting; reorder, stop, remove. **History**: every action with its reason. **Held trailers**: restore or delete. |
| **Movies** | Every movie in the chosen libraries with its trailer: Grab, Replace, Pick video, Remove, Skip, in bulk or one by one. |
| **Not found** | Movies where no trailer was found or the download failed: paste a link, use the closest match, recheck. |
| **Trailer settings** | **Trailers** (libraries, where, quality, format, file type), **Finding the right trailer**, **YouTube sign-in**, **Safety**. |
| **Schedule & speed** | **Schedule** (how often, time windows, days off), **While someone is watching**, **Speed**. |
| **Tools** | Programs check and paths, Test search, Test sign-in, Clean up. |

</details>

<details>
<summary><b>🧪 Good to know</b></summary>

- **Trailer names** follow Jellyfin's rules: anything in a `trailers` folder, or a name ending in `-trailer`. Jellyfin picks new trailers up at the next library scan, which the plugin starts for you after a run.
- **Slow connection?** Use the Gentle speed, a download speed cap and an overnight time window, and keep "don't download while someone is watching" on.
- **Held trailers** live in a hidden `.ytg-held` folder inside the movie's folder and end in `.held`, so Jellyfin never lists them.
- **Troubleshooting:** if nothing happens, check **Status** (switch on? outside the time window? paused by YouTube? someone watching?), then **Tools → Programs** (yt-dlp and the JavaScript runtime found and new enough?), then **History** and **Not found** (every skip or failure says why).

</details>

<details>
<summary><b>⬆️ Updating</b></summary>

Jellyfin shows an update under **Dashboard → Plugins** when a newer release is published. Click **Update**, then restart Jellyfin. If the new version doesn't appear, remove and re-add the repository URL to refresh Jellyfin's cached list.

</details>

<details>
<summary><b>🔧 Building from source</b></summary>

Needs the .NET 10 SDK. Run `./build.sh`; the plugin DLL and `meta.json` land in `dist/`. Releases are built automatically by the GitHub Action in `.github/workflows/release.yml` (it runs `make-release.sh`) whenever `VERSION` is bumped.

</details>

## 📄 License

GPL-3.0. See [LICENSE](LICENSE).
