using System.Buffers;
using System.Diagnostics;
using Windows.Globalization;
using Windows.Media.Ocr;

namespace WardogsScanner;

internal record ScanResult(Video Video, List<HudEvent> Events, double Wall, int Frames, string Decoder)
{
    public IReadOnlyList<BalancePoint> Money { get; init; } = [];
}
internal record LiveRow(double Time, string Label);
internal record ScanUpdate(double Time, double Duration, int Count, LiveRow[] Added);
internal static class Scanner
{
    public const int Width = 840, Height = 352;
    private const int EventBytes = Width * Height;
    private const int Bytes = EventBytes + Width * WalletReader.Height;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int, int, string), bool> DecoderChoices = new();

    private static async Task<bool> ChooseDecoder(Video v, CancellationToken token)
    {
        var key = (v.Codec, v.Width, v.Height, v.PixelFormat);
        if (DecoderChoices.TryGetValue(key, out bool gpu)) return gpu;
        if (v.Duration < 40) return false;
        // Throughput depends on the CPU, adapter, driver, codec and recording size.
        // Time actual decode on this input, including transfer of the sampled frames.
        double seek = Math.Min(60, v.Duration / 4);
        async Task<double> Time(bool hardware)
        {
            var watch = Stopwatch.StartNew();
            string[] device = hardware ? ["-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11"] : [];
            string format = v.PixelFormat.Contains("10") ? "p010le" : "nv12";
            string vf = "fps=3" + (hardware ? ",hwdownload,format=" + format : "") + ",crop=iw/4:ih/6:iw-ow:0,format=gray";
            await Media.Run("ffmpeg", ["-v","error","-nostdin",..device,"-ss",Media.Number(seek),"-i",v.Path,"-t","12","-map","0:v:0",
                "-vf",vf,"-an","-sn","-threads","1","-f","null","-"], token);
            return watch.Elapsed.TotalSeconds;
        }
        double gpuTime;
        try { gpuTime = await Time(true); } catch (IOException) { gpuTime = double.PositiveInfinity; }
        double cpuTime;
        try { cpuTime = await Time(false); } catch (IOException) { cpuTime = double.PositiveInfinity; }
        gpu = gpuTime < cpuTime * 0.9;
        DecoderChoices[key] = gpu;
        return gpu;
    }
    private static bool SceneChanged(byte[] frame, byte[] thumbnail, bool update)
    {
        int i = 0, total = 0;
        for (int y = 8; y < Height; y += 16)
            for (int x = 8; x < Width; x += 16)
            {
                byte value = frame[y * Width + x];
                total += Math.Abs(thumbnail[i] - value);
                if (update) thumbnail[i] = value;
                i++;
            }
        return total > 19 * i;
    }
    public static async Task<ScanResult> Scan(Video v, int fps, IProgress<ScanUpdate>? progress,
        CancellationToken token, string device = "auto", Action<double, string>? trace = null)
    {
        var watch = Stopwatch.StartNew();
        var engines = Enumerable.Range(0, 3).Select(_ => OcrEngine.TryCreateFromLanguage(new Language("en"))
            ?? throw new InvalidOperationException("Install English OCR in Windows Settings > Time & language > Language & region > English > Language options.")).Select(e => new HudReader(e)).ToArray();
        bool hw = device == "d3d11" || device == "auto" && v.PixelFormat is ("yuv420p" or "yuvj420p" or "yuv420p10le");
        if (hw && device == "auto") hw = await ChooseDecoder(v, token);
        try { return await Decode(hw); }
        catch (DecoderException) when (hw && device == "auto" && !token.IsCancellationRequested) { return await Decode(false); }

        async Task<ScanResult> Decode(bool hardware)
        {
            var tracker = new Tracker(fps);
            var wallet = new BalanceTracker();
            var moneyEngine = OcrEngine.TryCreateFromLanguage(new Language("en"))!;
            int width = Math.Clamp((int)Math.Round(v.Height * 420.0 / 1080 / 2) * 2, 2, v.Width);
            int height = Math.Max(2, (int)Math.Round(v.Height * 176.0 / 1080 / 2) * 2);
            int top = (int)Math.Round(v.Height * 56.0 / 1080 / 2) * 2;
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
            if (hardware) args.AddRange(["-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11"]);
            string download = hardware ? "hwdownload,format=" + (v.PixelFormat.Contains("10") ? "p010le" : "nv12") + "," : "";
            int rate = fps == 3 ? 6 : fps;
            int walletWidth = Math.Clamp((int)Math.Round(v.Height * (WalletReader.StripWidth / 1080.0) / 2) * 2, 2, width);
            string filter = $"setpts=PTS-STARTPTS,fps={rate}:start_time=0:round=up,{download}crop={width}:{top+height}:iw-ow:0,split[feed][header];" +
                $"[feed]crop=iw:{height}:0:{top},scale={Width}:{Height}:flags=bicubic,format=gray[events];" +
                $"[header]crop={walletWidth}:{top}:iw-ow:0,scale={WalletReader.StripWidth}:{WalletReader.Height}:flags=area,format=gray,pad={Width}:ih:0:0[money];" +
                "[events][money]vstack";
            args.AddRange(["-i", v.Path, "-map", "0:v:0", "-an", "-sn", "-dn", "-vf", filter, "-threads", "1", "-f", "rawvideo", "pipe:1"]);
            using var p = Media.Start("ffmpeg", args);
            using var reg = token.Register(() => Media.Stop(p));
            var err = p.StandardError.ReadToEndAsync();
            var pending = new Queue<(double Time, Task<List<Reading>> Work)>();
            int frames = 0, decoded = 0, reported = 0;
            byte[] thumbnail = new byte[((Width + 15) / 16) * ((Height + 15) / 16)];
            var updates = Stopwatch.StartNew();
            async Task Consume()
            {
                var (time, work) = pending.Dequeue();
                var rows = await work;
                tracker.Add(time, rows);
                if (progress != null && updates.ElapsedMilliseconds >= 180)
                {
                    var added = tracker.Events.Skip(reported).Select(e => new LiveRow(e.Start, e.First.Label)).ToArray();
                    reported = tracker.Events.Count;
                    progress.Report(new(time, v.Duration, reported, added));
                    updates.Restart();
                }
            }
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var buffer = ArrayPool<byte>.Shared.Rent(Bytes);
                    int size;
                    try { size = await p.StandardOutput.BaseStream.ReadAtLeastAsync(buffer.AsMemory(0, Bytes), Bytes, false, token); }
                    catch { ArrayPool<byte>.Shared.Return(buffer); throw; }
                    if (size != Bytes)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        token.ThrowIfCancellationRequested();
                        if (size != 0) throw new DecoderException("Truncated decoder frame.");
                        break;
                    }
                    int index = decoded++;
                    double time = index / (double)rate;
                    if (fps == 3)
                    {
                        bool baseFrame = index % 2 == 0;
                        bool changed = SceneChanged(buffer, thumbnail, baseFrame);
                        if (!baseFrame && time > 1 && !changed)
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                            continue;
                        }
                    }
                    try { await wallet.Observe(buffer, EventBytes, Width, time, moneyEngine, trace); }
                    catch { ArrayPool<byte>.Shared.Return(buffer); throw; }
                    var engine = engines[frames % engines.Length];
                    pending.Enqueue((time, Task.Run(() => Recognize(engine, buffer, time, trace))));
                    frames++;
                    if (pending.Count == engines.Length) await Consume();
                }
                while (pending.Count > 0) await Consume();
                await p.WaitForExitAsync(token);
                var error = await err;
                token.ThrowIfCancellationRequested();
                if (p.ExitCode != 0 || (frames == 0 && v.Duration >= 1.0 / fps))
                    throw new DecoderException("Video decode failed. " + error.Trim());
            }
            finally
            {
                Media.Stop(p);
                await Task.WhenAll(pending.Select(x => x.Work));
            }
            return new(v, tracker.Finish(), watch.Elapsed.TotalSeconds, frames, hardware ? "D3D11" : "CPU") { Money = wallet.Points };
        }
    }

    private static async Task<List<Reading>> Recognize(HudReader engine, byte[] pixels, double time, Action<double, string>? trace)
    {
        try
        {
            return await engine.Read(pixels, time, trace);
        }
        finally { ArrayPool<byte>.Shared.Return(pixels); }
    }
    private sealed class DecoderException(string message) : IOException(message);
}
