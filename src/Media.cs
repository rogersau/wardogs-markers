using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace WardogsMarkers;

internal record Video(string Path, int Width, int Height, double Duration, string PixelFormat,
    string Codec = "", string FieldOrder = "", long? StartPts = null, bool HasBFrames = false);
internal static class Media
{
    public static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    public static Process Start(string tool, IEnumerable<string> args, bool redirectInput = false)
    {
        string file = tool + ".exe";
        // The single-file runtime exposes its private extraction directory here.
        var search = (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(AppContext.BaseDirectory);
        string? bundled = search.Select(dir => Path.Combine(dir, file)).FirstOrDefault(File.Exists);
        var info = new ProcessStartInfo(bundled ?? file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException($"Could not start {tool}.");
    }

    public static void Stop(Process p)
    {
        try { if (!p.HasExited) p.Kill(true); }
        catch (InvalidOperationException) { }
    }

    public static async Task<string> Run(string tool, IEnumerable<string> args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var p = Start(tool, args);
        using var registration = token.Register(() => Stop(p));
        var error = p.StandardError.ReadToEndAsync();
        string result = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        string detail = await error;
        token.ThrowIfCancellationRequested();
        if (p.ExitCode != 0) throw new IOException($"{tool}: {detail.Trim()}");
        return result;
    }

    public static async Task<Video> Probe(string path, CancellationToken token)
    {
        string json = await Run("ffprobe", ["-v","error","-select_streams","v:0","-show_entries",
            "stream=width,height,duration,pix_fmt,codec_name,field_order,start_pts,has_b_frames:format=duration","-of","json",path], token);
        using var doc = JsonDocument.Parse(json);
        var streams = doc.RootElement.GetProperty("streams");
        if (streams.GetArrayLength() == 0) throw new InvalidDataException("No video stream in " + path);
        var s = streams[0];
        double Seconds(JsonElement item) => item.TryGetProperty("duration", out var d) &&
            double.TryParse(d.GetString(), CultureInfo.InvariantCulture, out var sec) ? sec : 0;
        double duration = Seconds(s);
        if (duration <= 0) duration = Seconds(doc.RootElement.GetProperty("format"));
        if (duration <= 0 || !double.IsFinite(duration)) throw new InvalidDataException("Unknown recording length.");
        string Text(string property) => s.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";
        return new(path, s.GetProperty("width").GetInt32(), s.GetProperty("height").GetInt32(), duration,
            Text("pix_fmt"), Text("codec_name"), Text("field_order"),
            s.TryGetProperty("start_pts", out var pts) && pts.ValueKind == JsonValueKind.Number ? pts.GetInt64() : null,
            s.TryGetProperty("has_b_frames", out var bFrames) && bFrames.ValueKind == JsonValueKind.Number && bFrames.GetInt32() > 0);
    }
}
