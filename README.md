# Stillwave

A Windows music player for lossless and open music catalogs. Written in C# on WPF with a
bundled Python runtime for audio decoding.

<p align="center">
  <img src="Source/Assets/stillwave-logo.png" alt="Stillwave" width="420">
</p>

## What it plays

| Source | What you get |
| --- | --- |
| **24bit.net** | True 24-bit/192 kHz FLAC masters, resolved from the album page without an account |
| **MusicBrainz** | The metadata backbone — artist, release, and recording graphs |
| **Funkwhale** | Community-run open music libraries |
| **Internet Archive** | Public-domain and netlabel releases, including lossless |
| **YouTube** | Keyless playback, plus any MusicBrainz-linked video |

The source picker lives in **Settings**, and **24bit** is the default.

## Features

- **Lossless playback** — FLAC, AIFF, and ALAC, decoded locally through PyAV
- **Automatic caching** — played tracks are cached temporarily; the **Download** button saves
  a copy permanently to a `music` folder beside the executable
- **Local playlist** — every permanent download appears as a virtual `Local` playlist
- **Synchronised lyrics** — LRC parsing with a scrolling, click-to-seek lyric view
- **Queue** — reorderable up next, with shuffle and repeat
- **Library** — playlists, liked tracks, and recent history in `%LOCALAPPDATA%\Stillwave`

## Install

Download `Stillwave-Setup-1.9.1.exe` from the [releases page](https://github.com/bilalkhan360/stillwave/releases)
and run it.

The installer bundles a Python 3.12 runtime with MusicDL, PyAV and patchright, so nothing else
is needed. Choose a per-user or per-machine install — the per-user option does not require
administrator rights.

**24bit needs Google Chrome installed.** The other sources do not. Chrome may be any browser's
default; Stillwave only looks for `chrome.exe` itself.

## Building from source

Requirements:

- 64-bit Windows 10 or 11 with .NET Framework 4
- The .NET Framework C# compiler (`csc.exe`)
- [Microsoft.Web.WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) 1.0.4022.49,
  extracted to `webview2-sdk/`
- A Python 3.12 runtime with `musicdl` and `av` in `Runtime/Python/`

Then:

```powershell
.\Build.ps1
```

This compiles `Stillwave.exe` into the repository root. Close the running app first — Windows
locks the executable while it is open.

### Installer

```powershell
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" .\installer\Stillwave.iss
```

The installer is written to `dist/`. It needs Inno Setup 6.

## Layout

```
Source/            C# and XAML sources
Source/Assets/     logo, app icon, and wordmark
Source/Build.ps1   compiler invocation
Build.ps1          wrapper that adds the bundled Python path
installer/         Inno Setup script
```

## Requirements at runtime

- 64-bit Windows 10 or later
- The Microsoft Edge WebView2 Runtime (preinstalled on Windows 11)

## Licence

Released under the MIT Licence. See [LICENSE](LICENSE).
