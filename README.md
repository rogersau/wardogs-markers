# WARDOGS Timeline Scanner

Find kills and other events in your WARDOGS recordings, make highlight MP4s, and see how your wallet changed during a session. Everything runs on your PC.

## Quick Start

1. [Download WardogsScanner.exe for Windows x64](https://github.com/rogersau/wardogs-timeline-scanner/releases/latest/download/WardogsScanner.exe). You need Windows 10 version 2004 or later, or Windows 11, with English OCR installed under Windows language options.
2. Open the EXE and drag your recordings into the window. If you downloaded the [portable ZIP](https://github.com/rogersau/wardogs-timeline-scanner/releases/latest/download/WardogsScanner-win-x64.zip), extract it first.
3. Click **Scan recordings**. The grouped timeline starts with kills. Open **Event types** to include assists, objectives, medical events, and more.
4. Export the selected events as a CSV, editor markers (SRT), or a highlight MP4. Open **Session money…** for the balance chart and money CSV. **Import Steam events…** adds markers from a matching Steam recording timeline.

## How It Works

The scanner reads the English reward feed and wallet in the upper-right corner. Adaptive mode uses CPU decoding and checks three frames per second, with extra samples during scene changes. Fast and Detailed modes are also available. Hidden or unreadable HUD text can leave gaps. Each highlight starts 10 seconds before the event and ends 5 seconds after it. Nearby clips are joined.

The portable EXE includes .NET, FFmpeg and FFprobe. Its first launch unpacks them into your Windows user temp folder. For batch scans, run `./WardogsScanner.exe --help | Out-Host` in PowerShell.

## Building From Source

On Windows x64, install PowerShell 7 and the .NET 10 SDK. Run `./build.ps1` to download the checksum-verified FFmpeg 7.1.1 essentials tools and build `dist/portable/WardogsScanner.exe`. Run `dotnet test` with English OCR enabled and FFmpeg and FFprobe on PATH to test event detection, highlights, markers, Steam events and wallet changes.

If the HUD moves, start with the 1080p crop sizes in `src/Scanner.cs` and the wallet bounds in `src/WalletReader.cs`. Reward names are in `src/events.txt`. [Game data used for the event list](https://github.com/Kiyogitpy/wardogs-data-docs/tree/9161d7813b5e00c142e0ced917aaeb48aa164222/data/Wardogs)
