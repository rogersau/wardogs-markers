using System.Globalization;
using System.Text;

namespace WardogsMarkers;

internal static class Export
{
    public static string Timestamp(double value, bool srt = false)
    {
        long ms = (long)Math.Round(value * 1000);
        return $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}{(srt ? ',' : '.')}{ms % 1000:000}";
    }

    internal static (double Start, double End) Window(Video v, HudEvent e) =>
        (Math.Max(0, e.Start - 10), Math.Min(v.Duration, e.End + 5));

    // Publish only complete exports, including when replacing an existing result.
    private static void Write(string path, Action<StreamWriter> write)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new StreamWriter(temp, false, new UTF8Encoding(true))) write(writer);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    public static void Csv(string path, IEnumerable<ScanResult> scans) => Write(path, w =>
    {
        w.WriteLine("recording,start_seconds,end_seconds,start,end,types,cash,xp,source_text,catalogued,samples,source");
        foreach (var s in scans)
            foreach (var e in s.Events)
            {
                string[] fields = [s.Video.Path,Media.Number(e.Start),Media.Number(e.End),Timestamp(e.Start),Timestamp(e.End),
                    e.First.Label,e.Cash,e.Xp,e.First.Raw,e.Source == "HUD" ? e.First.Known.ToString() : "",e.Source == "HUD" ? e.Samples.ToString(CultureInfo.InvariantCulture) : "",e.Source];
                w.WriteLine(string.Join(',', fields.Select(x => "\"" + x.Replace("\"", "\"\"") + "\"")));
            }
    });

    public static void MoneyCsv(string path, ScanResult scan) => Write(path, w =>
    {
        w.WriteLine("recording,first_seen_seconds,first_seen,last_seen_seconds,last_seen,balance,change,net_change");
        long? previous = null;
        string file = scan.Video.Path.Replace("\"", "\"\"");
        foreach (var p in scan.Money)
        {
            w.WriteLine(FormattableString.Invariant($"\"{file}\",{Media.Number(p.Time)},{Timestamp(p.Time)},{Media.Number(p.LastSeen)},{Timestamp(p.LastSeen)},{p.Balance},{p.Balance-previous},{p.Balance-scan.Money[0].Balance}"));
            previous = p.Balance;
        }
    });
    public static void Srt(string path, ScanResult scan) => Write(path, w =>
    {
        w.WriteLine($"1\n00:00:00,000 --> {Timestamp(Math.Min(1, scan.Video.Duration), true)}\nSTART OF RECORDING | {Path.GetFileName(scan.Video.Path)}\n");
        int n = 1;
        foreach (var e in scan.Events)
        {
            var (start, end) = Window(scan.Video, e);
            w.WriteLine($"{++n}\n{Timestamp(start, true)} --> {Timestamp(end, true)}\n{e.First.Label} | Original time {Timestamp(e.Start)}\n");
        }
    });

    public static async Task Reel(string path, ScanResult scan, CancellationToken token)
    {
        if (scan.Events.Count == 0) return;
        var cuts = new List<(double Start, double End)>();
        foreach (var e in scan.Events)
        {
            var cut = Window(scan.Video, e);
            if (cuts.Count > 0 && cut.Start <= cuts[^1].End + 1)
                cuts[^1] = (cuts[^1].Start, Math.Max(cuts[^1].End, cut.End));
            else cuts.Add(cut);
        }
        var temp = Directory.CreateTempSubdirectory("WardogsReel");
        string partial = path + "." + Guid.NewGuid().ToString("N") + ".mp4";
        try
        {
            // Already edited montages can be completely covered by the requested windows.
            // Remux compatible streams once to preserve their original quality and timestamps.
            if (cuts.Count == 1 && cuts[0].Start == 0 && cuts[0].End >= scan.Video.Duration - 0.001)
            {
                try
                {
                    await Media.Run("ffmpeg", ["-v","error","-nostdin","-y","-i",scan.Video.Path,
                        "-map","0:v:0","-map","0:a?","-c","copy","-movflags","+faststart",partial], token);
                    token.ThrowIfCancellationRequested();
                }
                catch (IOException) { File.Delete(partial); }
                if (File.Exists(partial)) { File.Move(partial, path, true); return; }
            }
            var files = new List<string>();
            string encoder = "h264_nvenc";
            foreach (var cut in cuts)
            {
                string file = $"clip{files.Count:D6}.mp4";
                async Task Encode(string codec)
                {
                    string[] quality = codec == "libx264" ? ["-preset", "veryfast", "-crf", "19"] : ["-preset", "p4", "-cq", "19", "-b:v", "0"];
                    await Media.Run("ffmpeg", ["-v","error","-nostdin","-y","-ss",Media.Number(cut.Start),"-i",scan.Video.Path,
                        "-t",Media.Number(cut.End-cut.Start),"-map","0:v:0","-map","0:a?","-c:v",codec,..quality,
                        "-pix_fmt","yuv420p","-c:a","aac","-b:a","192k",Path.Combine(temp.FullName,file)], token);
                }
                try { await Encode(encoder); }
                catch (IOException) when (encoder == "h264_nvenc" && files.Count == 0) { encoder = "libx264"; await Encode(encoder); }
                files.Add("file '" + file + "'");
            }
            string list = Path.Combine(temp.FullName, "concat.txt");
            await File.WriteAllLinesAsync(list, files, new UTF8Encoding(false), token);
            await Media.Run("ffmpeg", ["-v","error","-nostdin","-f","concat","-safe","1","-i",list,"-map","0:v:0","-map","0:a?",
                "-c","copy","-movflags","+faststart",partial], token);
            token.ThrowIfCancellationRequested();
            File.Move(partial, path, true);
        }
        finally { File.Delete(partial); temp.Delete(true); }
    }
}
