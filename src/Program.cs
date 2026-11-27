using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WardogsScanner;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint id);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].StartsWith("--"))
        {
            AttachConsole(uint.MaxValue);
            return Cli(args).GetAwaiter().GetResult();
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(args));
        return 0;
    }

    internal static string Stem(string file, IEnumerable<string> paths)
    {
        string stem = Path.GetFileNameWithoutExtension(file);
        if (paths.Count(p => string.Equals(Path.GetFileNameWithoutExtension(p), stem, StringComparison.OrdinalIgnoreCase)) < 2) return stem;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(file).ToUpperInvariant())));
        return stem + "_" + hash[..10];
    }

    internal static string ReelPath(string dir, string stem, IEnumerable<string> inputs)
    {
        string path = Path.GetFullPath(Path.Combine(dir, stem + "_highlights.mp4"));
        if (inputs.Select(Path.GetFullPath).Contains(path, StringComparer.OrdinalIgnoreCase))
            throw new IOException("The highlight filename matches an input recording. Choose another output folder.");
        return path;
    }

    private static async Task<int> Cli(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            if (args[0] == "--help")
            {
                Console.WriteLine("WardogsScanner --check  (check video tools and Windows English OCR)");
                Console.WriteLine("WardogsScanner --scan [--fps 1..8] [--device auto|cpu|d3d11] [--highlights] [--all-events | --group NAME | --event LABEL] [--trace] [--steam TIMELINE.json --offset SECONDS] --out DIRECTORY VIDEO...");
                return 0;
            }
            if (args[0] == "--check")
            {
                foreach (string tool in new[] { "ffmpeg", "ffprobe" })
                {
                    string version = await Media.Run(tool, ["-version"], stop.Token);
                    Console.WriteLine(version.Split('\n')[0].Trim());
                }
                bool english = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en")) != null;
                Console.WriteLine(english ? "English OCR ready." : "English OCR is missing. Install English OCR in Windows language options.");
                return english ? 0 : 2;
            }
            if (args[0] != "--scan") throw new ArgumentException("Use --help for command syntax.");
            var files = new List<string>();
            string? output = null;
            string? steam = null;
            double offset = 0;
            int fps = 3;
            bool highlights = false, trace = false;
            var selection = new EventSelection();
            string device = "auto";
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--steam": steam = args[++i]; break;
                    case "--offset": offset = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--fps": fps = int.Parse(args[++i]); break;
                    case "--device": device = args[++i]; break;
                    case "--highlights": highlights = true; break;
                    case "--trace": trace = true; break;
                    case "--kills-only": selection.Preset("Kills"); break;
                    case "--all-events": selection.Preset("All"); break;
                    case "--group":
                        string group = args[++i];
                        if (!Catalogue.Groups.Contains(group, StringComparer.OrdinalIgnoreCase))
                            throw new ArgumentException("Available groups: " + string.Join(", ", Catalogue.Groups));
                        selection.SetGroup(group, true); break;
                    case "--event": selection.SetType(args[++i], true); break;
                    case "--out": output = args[++i]; break;
                    default:
                        if (args[i].StartsWith("--")) throw new ArgumentException("Unknown option " + args[i]);
                        files.Add(Path.GetFullPath(args[i])); break;
                }
            }
            if (files.Count == 0 || output == null || fps is < 1 or > 8 || device is not ("auto" or "cpu" or "d3d11"))
                throw new ArgumentException("Supply an output directory and recordings. See --help.");
            if (!double.IsFinite(offset) || (steam != null && files.Count != 1) || (offset != 0 && steam == null))
                throw new ArgumentException("Pair a Steam timeline with one video and a finite clock offset.");
            Directory.CreateDirectory(output);
            int failed = 0;
            foreach (string file in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var v = await Media.Probe(file, stop.Token);
                    var s = await Scanner.Scan(v, fps, null, stop.Token, device, trace ? (t, line) => Console.WriteLine($"{t:F3}\t{line}") : null);
                    if (steam != null) s = SteamEvents.Combine(s, SteamEvents.Read(steam, v, offset));
                    s = selection.Apply(s);
                    string stem = Stem(file, files);
                    Export.Csv(Path.Combine(output, stem + ".csv"), [s]);
                    var moneyDirectory = Directory.CreateDirectory(Path.Combine(output, "money"));
                    Export.MoneyCsv(Path.Combine(moneyDirectory.FullName, stem + ".csv"), s);
                    Export.Srt(Path.Combine(output, stem + ".srt"), s);
                    Console.WriteLine($"{Path.GetFileName(file)} | {s.Events.Count} events | {s.Frames} samples | {s.Decoder} | {s.Wall:F2}s | {v.Duration / s.Wall:F1}x");
                    if (highlights) await Export.Reel(ReelPath(output, stem, files), s, stop.Token);
                }
                catch (Exception e) when (!stop.IsCancellationRequested) { Console.Error.WriteLine(file + " | " + e.Message); failed++; }
            }
            return failed == 0 ? 0 : 1;
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }

}
