# Stillwave

Stillwave is a portable music player for 64-bit Windows 10 and 11. Extract the download and open **Stillwave.exe**. Keep the bundled WebView2 support files beside the executable. Embedded YouTube playback uses the [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/).

## Search, listen, and save music

- **Home** shows the weekly top recordings reported by [ListenBrainz](https://listenbrainz.readthedocs.io/en/latest/users/api/statistics.html). Select a track to play it or add it to a playlist.
- **All sources** searches MusicBrainz and the existing public audio sources. Use the **Songs**, **Artists**, and **Albums** filters to narrow the results. Select an artist to browse recordings or an album to see its track list.
- **Play track** checks the Internet Archive and Funkwhale for a matching public FLAC when you select a MusicBrainz recording. If a matching FLAC cannot play, Stillwave looks for a YouTube video. Try searching for **Tajdar-e-Haram** and selecting Atif Aslam's song.
- You can paste a YouTube video link into the search bar or use **Find on YouTube** to look for a recording in your browser. The embedded player appears in the track panel and pauses when you switch away from Stillwave. Some YouTube videos require opening the original page.
- Click **+** beside **Your library** to name a playlist, then use **Add to playlist** on a track to save it. Playlists are stored locally under **%LOCALAPPDATA%\Stillwave**. The heart beside any track adds it to **Liked songs**, which is created on first use. Start playback from an album, artist, search result, chart, or playlist to play through its tracks.
- The player bar carries shuffle, previous, play/pause, next, repeat (off → all → one), seek, lyrics, queue, download and volume. The queue and lyrics buttons open a drawer on the right; only one is shown at a time.

## Automatic YouTube search

A YouTube Data API v3 key enables wider YouTube search and automatic matching when MusicBrainz does not already have a link. Linked videos and pasted links work without a key. Follow [Google's setup instructions](https://developers.google.com/youtube/v3/getting-started), enable **YouTube Data API v3** in your project, and paste the key into **Stillwave → Settings**. Stillwave protects a saved key with Windows user encryption. You can also set **STILLWAVE_YOUTUBE_API_KEY** for the launch session.

## Audio sources

**Funkwhale** uses the public [Open Audio](https://open.audio/about) catalog. **Internet Archive** searches public live recordings, independent releases, historical audio, and Hi Fidelity uploads. **MusicDL** searches the providers available in the local Python environment and shows the available formats and source pages.

For public Internet Archive FLAC, Stillwave resolves the delivery URL when you press Play and checks a four-byte range for the FLAC signature. Supported files stream directly from the Archive's delivery host. Stillwave falls back to a temporary playback buffer when direct streaming cannot start. Stillwave verifies other lossless formats before buffered playback and releases the buffer when you switch tracks or close the player.

## 24bit lossless

**24bit** searches [24bit.net](https://www.24bit.net) and plays its masters directly. Stillwave keeps a real Chrome alive in the background (driven by the patched CDP in **Bit24Bridge.py**, which clears the site's Cloudflare Turnstile checkbox) and reads the lossless delivery URL out of each track page. Chrome's window is parked off-screen at -32768,-32768, so nothing is ever visible and nothing appears in the app.

Nothing is required to play: the lossless URL comes from the metadata endpoint, which is not a page read and is not metered by the site's visit cap.

### Cached versus downloaded

Stillwave keeps two kinds of local copy, and the difference matters:

- **Cached** (automatic). While a track plays, a copy is written to **%LOCALAPPDATA%\Stillwave\bit24\buffer** so the next play is instant and costs nothing. This copy is disposable: it is evicted oldest-first once the buffer passes 3 GB or a file is older than 30 days. Nothing here is meant to be kept.
- **Downloaded** (on request). The **Download** button beside a track — or the one in the player bar — writes a permanent copy into the **music** folder beside the executable. If the track is already cached, the cached file is simply renamed into place instead of being fetched twice. Downloaded files are named `Artist - Title.flac`; **music\index.json** maps each 24bit id to its file name, which is how a downloaded track is found again. A green tick replaces the arrow once a track is downloaded, and the heart fills when a track is in **Liked songs**.

If the music folder cannot be created or written to, Stillwave falls back to **%LOCALAPPDATA%\Stillwave\bit24** and keeps working.

### Lyrics

The metadata payload carries the track's **lrc** text, so lyrics are captured on the same call that resolves the audio and never cost a second request. Press the lyrics button in the player bar to open the drawer; the current line is highlighted and scrolled into view as the track plays. Lyrics are remembered per track, so a downloaded track keeps them without another fetch.

24bit also caps how many track pages one network may read per day. That cap only guards the track page itself, so it no longer stops playback; search and already-downloaded tracks keep working regardless.

24bit needs a Python interpreter that can import **patchright** (`pip install patchright`) and Google Chrome. Stillwave probes for one at first use and reports what it finds in **%LOCALAPPDATA%\Stillwave\bit24\log.txt**.

## Build from source

Extract the [Microsoft.Web.WebView2 1.0.4022.49 NuGet package](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4022.49) as a ZIP. On 64-bit Windows with .NET Framework enabled, run the build from the Stillwave source folder.

~~~powershell
.\Build.ps1 -WebView2Sdk 'C:\path\to\extracted\package'
~~~

The build creates **Stillwave.exe** and copies the required WebView2 libraries alongside it.

## MusicDL on another computer

Install Python 3.12 and open Stillwave from the same PowerShell session in which you set the interpreter path.

~~~powershell
py -3.12 -m venv .musicdl
.\.musicdl\Scripts\python.exe -m pip install musicdl==2.14.2
$env:STILLWAVE_MUSICDL_PYTHON = (Resolve-Path .\.musicdl\Scripts\python.exe).Path
.\Stillwave.exe
~~~

You can pass **-MusicDlPython** to **Build.ps1** to use an interpreter path relative to the compiled app. MusicDL is installed separately under its noncommercial license.
