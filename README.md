# Wardogs Markers

Find kills in your WARDOGS recordings, cut highlight MP4s, and see how much money you made. Your recordings stay on your device.

[Open Wardogs Markers in your browser](https://rogersau.github.io/wardogs-markers/) · [Download the Windows app](https://github.com/rogersau/wardogs-markers/releases/latest/download/WardogsMarkers.exe)

## Quick start

1. Open the web app in a recent desktop Chrome or Edge browser, or run the portable Windows EXE. The EXE needs 64-bit Windows 10 (version 2004 or later) or Windows 11 with English OCR installed under language options.
2. Drop your recordings into the window. The browser starts scanning immediately. On Windows, click **Scan recordings**.
3. The timeline starts with kills. Open **Event types** to include assists, objectives, medical events, or individual rewards. Tick the events you want to keep.
4. Download a CSV, editor markers (SRT), or highlight MP4s. **Session money** shows your opening and closing balance and lets you export the changes. The Windows app can also import a Steam recording timeline.

## How it works

The browser reads MP4, MKV, MOV, and WebM files from disk as needed. It samples the English reward feed and wallet three times a second, skips unchanged strips, and reads changed text locally with Tesseract.js. For supported progressive H.264 MP4/MOV recordings, it skips disposable non-reference pictures between scan timestamps—and on multi-core Windows Chrome/Edge, overlaps independent keyframe groups across hardware and software decoders. The first scan that needs OCR downloads the English reader from this site.

The Windows app uses Windows English OCR and a native H.264 MP4 rewriter that skips disposable non-reference pictures without lowering the sampling rate (falling back automatically for other formats or codecs). Both apps track rewards across brief feed gaps and open menus, and read both in-match and lobby wallet balances. A hidden HUD or a reward visible for less than one sample can still leave gaps.

Highlights include 10 seconds before the first sighting and 5 seconds after the last. Nearby selections are joined. The browser makes a downloadable MP4 for each separate window and copies the original audio when possible. Codec support depends on your browser and hardware, particularly for HEVC. The Windows download bundles FFmpeg, FFprobe, and .NET and can handle recordings your browser cannot decode.

## Command line (Windows)

```powershell
WardogsMarkers.exe --check
WardogsMarkers.exe --scan [--fps 1..8] [--device auto|cpu|d3d11] [--highlights] [--all-events | --group NAME | --event LABEL] [--trace] [--steam TIMELINE.json --offset SECONDS] --out DIRECTORY VIDEO...
```

Use `--device cpu` to force regular decoding for comparison against the default selective H.264 path (`--device auto`).

## Building from source

- **Windows** · With PowerShell 7 and the .NET 10 SDK, run `./build.ps1`. It verifies the FFmpeg 7.1.1 essentials download and writes `dist/portable/WardogsMarkers.exe`. Run `dotnet test` with English OCR enabled and FFmpeg and FFprobe on PATH.
- **Web** · With Node.js 22.12+ and npm, run `cd web`, then `npm ci`. Use `npm run dev` for local development. Run `npm run typecheck`, `npm test`, and `npm run build` for the static site in `web/dist/`. Pushes to `main` deploy it to GitHub Pages.

Both apps use the reward list in `src/events.txt` and wallet templates in `src/wallet-glyphs.txt`. If the HUD moves, update the 1080p bounds in `src/Scanner.cs`, `src/WalletReader.cs`, and `web/src/wallet.ts`. [WARDOGS event data](https://github.com/Kiyogitpy/wardogs-data-docs/tree/9161d7813b5e00c142e0ced917aaeb48aa164222/data/Wardogs)
