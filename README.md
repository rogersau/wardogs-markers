# WARDOGS Timeline Scanner for Windows

[**Download WardogsScanner.exe for Windows x64**](https://github.com/rogersau/wardogs-timeline-scanner/releases/latest/download/WardogsScanner.exe)

Double-click the downloaded EXE to launch. It includes the .NET desktop runtime, FFmpeg, FFprobe and their notices. On first launch it unpacks these files into your Windows user temp directory. It runs locally and accepts video files by drag and drop.

Requires Windows 10 version 2004 or later, or Windows 11, with English OCR enabled in Windows language options. Run `WardogsScanner.exe --check` to check the video tools and English OCR.

## Scan a recording

1. Add video files or drag recordings into the window.
2. Choose **Scan recordings** for a timeline or **Scan + create highlights** to also write an MP4 per recording.
3. **Kills** is the initial selection. Open **Event types** to check a whole category or individual labels. Changes apply immediately to completed scans.
4. Expand or collapse the groups in the results list. Each group shows its event count. CSV, editor markers and highlights use the selected types in recording order.
5. Open **Session money…** to see the first and last observed wallet balance, the net change, and a chart for the selected recording. Click the chart to select a timestamp in the list. You can switch recordings in this window.

The picker includes kills, assists, combat, medical, objectives, vehicles, construction, logistics and economy, spotting, friendly fire, and other events. Friendly-fire penalties and kill assists have their own selectable categories. The scanner always reads the full reward feed. Unfamiliar labels with repeated cash or XP evidence are available in **Other**.

**Adaptive** samples three times per second and checks intermediate frames at the start and during rapid scene changes. **Detailed** checks six times per second throughout. **Fast** checks once per second. Scan time depends on the codec, recording resolution, frame rate, CPU, GPU and storage. For longer videos the app times software and Direct3D 11 decoding on the recording, then reuses the faster choice for matching video formats in the batch.

## Exports

- **Export money CSV…** in the session money window saves each confirmed balance, its first and last sighting, the change since the previous balance, and the net since the first sighting. The CLI writes this automatically to `money\<recording>.csv` under the output directory. Money tracking works with every event selection.
- **CSV** includes the fields `recording,start_seconds,end_seconds,start,end,types`, followed by cash, XP, source text, catalogue status, sample count and source. Times refer to the notification's first and last recognized appearance.
- **Editor markers** creates an SRT for each recording, starting with an alignment note at zero. Markers extend from ten seconds before the first sighting to five seconds after the last, bounded by the video's duration.
- **Highlights** creates `<recording>_highlights.mp4`. Overlapping windows and gaps of up to one second are merged. A reel covering the whole recording copies compatible streams directly. For cuts, each source audio stream is carried through as an AAC track. Encoding uses NVIDIA NVENC when available and falls back to software H.264. Rendered files replace earlier exports of the same name on successful completion. A recording with zero selected events produces no reel.
- **Stop** cancels the current operation. Previously completed recordings stay available. Files with identical base names in a batch receive distinct output names.

## Event coverage

The recognizer reads the upper-right English reward feed. Its vocabulary includes 130 display labels from ten exported WARDOGS reward-feed data tables, including conditional variants. It also accepts newly observed labels. It tracks concurrent rows, votes across frames for reward values, and checks for a fresh payout when a label repeats. [Game data snapshot](https://github.com/Kiyogitpy/wardogs-data-docs/tree/9161d7813b5e00c142e0ced917aaeb48aa164222/data/Wardogs)

For an original Steam recording, select one video and use **Import Steam events** to add the game's own markers, such as a death or double kill. Pick its matching timeline JSON and set the clock offset if needed. Video time in seconds equals the Steam entry time in milliseconds divided by 1,000, plus the offset. The file picker accepts Steam timeline files from the recording library's `timelines` directory. Reimporting replaces that recording's imported markers. HUD detections and Steam markers retain their source in the results.

Edited montages may contain several unrelated clock segments. Use the HUD scan for those. A hidden or relocated HUD, heavily compressed text, fades, and events that disappear between samples can cause misses. One notification that remains visually identical across two awards can be indistinguishable from a single award.

Money tracking reads the English account balance in the upper-right gameplay HUD and the wallet box beside the token counter in menus. Each change requires repeated readings. The chart leaves gaps when the balance cannot be confirmed for more than three seconds. A change across a gap can include several transactions. The first and last confirmed balances define the recording's net change.

## Command line

From PowerShell, pipe output to `Out-Host` to wait for the Windows desktop executable and see the summary.

```powershell
.\WardogsScanner.exe --scan --out D:\Timelines --highlights "D:\Game Recordings\match.mp4" | Out-Host
.\WardogsScanner.exe --scan --out D:\Timelines --group Medical --event "FOB HACKED" "D:\Game Recordings\match.mp4" | Out-Host
.\WardogsScanner.exe --scan --out D:\Timelines --all-events --fps 6 match1.mkv match2.mp4 | Out-Host
```

The CLI also defaults to kills. Repeat `--group` or `--event` to include more types. Use `--device auto|cpu|d3d11` to choose decoding. `--fps 1..8` selects the sample rate, with 3 enabling adaptive scanning. `--steam FILE --offset SECONDS` pairs one timeline with one video. CSV and SRT are written per recording. A batch continues after a failed input and returns a nonzero exit code if any input failed.

## Build and test

Use PowerShell 7, the .NET 10 SDK and the Gyan FFmpeg 7.1.1 full Windows build with ffmpeg.exe and ffprobe.exe on PATH. The workflow verifies the upstream archive by SHA-256. The build produces `dist/portable/WardogsScanner.exe`. GitHub Actions builds the executable on Windows for pushes and pull requests. Version tags publish the executable and its SHA-256 checksum to Releases.

```powershell
.\build.ps1
.\tests\Test-Catalogue.ps1
.\tests\Test-Money.ps1
```

The catalogue test renders every label into a video with stacked notifications. It also checks new labels, simultaneous identical events, kills-only defaults, group and individual selection, Steam alignment, SRT output and multiple audio tracks.
