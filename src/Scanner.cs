using System.Buffers;
using System.Diagnostics;

namespace WardogsMarkers;

internal record ScanResult(Video Video, List<HudEvent> Events, double Wall, int Frames, string Decoder)
{
    public IReadOnlyList<BalancePoint> Money { get; init; } = [];
}
internal record LiveRow(double Time, string Label);
internal record ScanUpdate(double Time, double Duration, int Count, LiveRow[] Added, bool Restarted = false);
internal static class Scanner
{
    // HUD geometry in 1080p pixels, anchored to the right edge of the screen.
    private const int ReferenceHeight = 1080, FeedWidth = 420, FeedHeight = 176;
    public const int Width = FeedWidth * 2, Height = FeedHeight * 2;
    private const int EventBytes = Width * Height;
    private const int Bytes = EventBytes + Width * WalletReader.Height;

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
        token.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        int rate = fps == 3 ? 6 : fps;
        if (device == "auto")
        {
            using var sparse = SparseAvc.Open(v, rate, token, trace == null ? null : message => trace(0, message));
            if (sparse != null)
                try { return await Decode(v, fps, rate, progress, token, false, sparse, trace, watch); }
                catch (IOException) when (!token.IsCancellationRequested)
                {
                    trace?.Invoke(0, "Selective AVC could not decode this file. Retrying with the ordinary CPU decoder.");
                    progress?.Report(new(0, v.Duration, 0, [], true));
                }
        }
        return await Decode(v, fps, rate, progress, token, device == "d3d11", null, trace, watch);
    }

    private static async Task<ScanResult> Decode(Video v, int fps, int rate, IProgress<ScanUpdate>? progress,
        CancellationToken token, bool hardware, SparseAvc? sparse, Action<double, string>? trace, Stopwatch watch)
    {
        var engines = Enumerable.Range(0, 3).Select(_ => new HudReader()).ToArray();
        var tracker = new Tracker(fps);
        var wallet = new BalanceTracker();

        int Scale(int pixels) => Math.Max(2, (int)Math.Round(v.Height * (double)pixels / ReferenceHeight / 2) * 2);
        int width = Math.Min(v.Width, Scale(FeedWidth));
        int height = Scale(FeedHeight);
        int top = Scale(WalletReader.Height);
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        if (hardware) args.AddRange(["-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11"]);
        string download = hardware ? "hwdownload,format=" + (v.PixelFormat.Contains("10") ? "p010le" : "nv12") + "," : "";
        int walletWidth = Math.Min(width, Scale(WalletReader.StripWidth));
        string filter = $"setpts=PTS-STARTPTS,fps={rate}:start_time=0:round=up,{download}crop={width}:{top+height}:iw-ow:0,split[feed][header];" +
            $"[feed]crop=iw:{height}:0:{top},scale={Width}:{Height}:flags=bicubic,format=gray[events];" +
            $"[header]crop={walletWidth}:{top}:iw-ow:0,scale={WalletReader.StripWidth}:{WalletReader.Height}:flags=area,format=gray,pad={Width}:ih:0:0[money];" +
            "[events][money]vstack";
        args.AddRange(["-i", sparse == null ? v.Path : "pipe:0", "-map", "0:v:0", "-an", "-sn", "-dn", "-vf", filter, "-threads", "1", "-f", "rawvideo", "pipe:1"]);
        using var p = Media.Start("ffmpeg", args, sparse != null);
        using var reg = token.Register(() => Media.Stop(p));
        using var feedStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var err = p.StandardError.ReadToEndAsync();
        Task feed = sparse == null ? Task.CompletedTask : Task.Factory.StartNew(
            () => sparse.CopyTo(p.StandardInput.BaseStream, feedStop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var pending = new Queue<(double Time, Task<(List<Reading> Rows, bool Menu)> Work)>();
        Task walletWork = Task.CompletedTask;
        int frames = 0, decoded = 0, reported = 0;
        byte[] thumbnail = new byte[((Width + 15) / 16) * ((Height + 15) / 16)];
        var updates = Stopwatch.StartNew();
        async Task<bool> ObserveWallet(Task previous, byte[] buffer, double time)
        {
            await previous;
            return await wallet.Observe(buffer, EventBytes, Width, time, trace);
        }
        async Task<(List<Reading>, bool)> ReadFrame(HudReader engine, byte[] buffer, double time)
        {
            try
            {
                var hudWork = Task.Run(() => engine.Read(buffer, time, trace));
                var previousWallet = walletWork;
                var moneyWork = Task.Run(() => ObserveWallet(previousWallet, buffer, time));
                walletWork = moneyWork;
                await Task.WhenAll(hudWork, moneyWork);
                return (await hudWork, await moneyWork);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        async Task Consume()
        {
            var (time, work) = pending.Dequeue();
            var (rows, menu) = await work;
            tracker.Add(time, rows, menu);
            if (progress != null && updates.ElapsedMilliseconds >= 180)
            {
                var added = tracker.Events.Skip(reported).Select(e => new LiveRow(e.Start, e.First.Label)).ToArray();
                reported = tracker.Events.Count;
                progress.Report(new(time, v.Duration, reported, added));
                updates.Restart();
            }
        }
        bool succeeded = false;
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
                    if (size != 0) throw new IOException("Truncated decoder frame.");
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
                var engine = engines[frames % engines.Length];
                pending.Enqueue((time, ReadFrame(engine, buffer, time)));
                frames++;
                if (pending.Count == engines.Length) await Consume();
            }
            while (pending.Count > 0) await Consume();
            await p.WaitForExitAsync(token);
            var error = await err;
            token.ThrowIfCancellationRequested();
            if (p.ExitCode != 0 || (sparse != null && error.Length != 0) || (frames == 0 && v.Duration >= 1.0 / fps))
                throw new IOException("Video decode failed. " + error.Trim());
            await feed;
            succeeded = true;
        }
        catch (IOException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            feedStop.Cancel();
            Media.Stop(p);
            try { await Task.WhenAll(pending.Select(x => (Task)x.Work).Append(feed)); }
            catch when (!succeeded || token.IsCancellationRequested) { }
        }
        string decoder = hardware ? "D3D11" : sparse == null ? "CPU" : "CPU (selective AVC)";
        return new(v, tracker.Finish(), watch.Elapsed.TotalSeconds, frames, decoder) { Money = wallet.Points };
    }

}
