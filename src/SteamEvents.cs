using System.Globalization;
using System.Text.Json;

namespace WardogsScanner;

internal static class SteamEvents
{
    public const string Source = "Steam timeline";

    public static List<HudEvent> Read(string path, Video video, double offset)
    {
        using var file = File.OpenRead(path);
        using var doc = JsonDocument.Parse(file);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Expected a Steam game recording timeline with an entries array.");
        var events = new List<HudEvent>();
        foreach (var e in entries.EnumerateArray())
        {
            if (!e.TryGetProperty("type", out var type) || type.GetString() != "event") continue;
            string? title = e.TryGetProperty("title", out var name) ? name.GetString() : null;
            if (string.IsNullOrWhiteSpace(title)) continue;
            double Milliseconds(string key) => e.TryGetProperty(key, out var value) &&
                double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) && double.IsFinite(ms)
                ? ms : throw new InvalidDataException("Invalid Steam event " + key);
            double start = Milliseconds("time") / 1000 + offset;
            double end = start + (e.TryGetProperty("duration", out _) ? Math.Max(0, Milliseconds("duration") / 1000) : 0);
            if (start >= video.Duration || end < 0) continue;
            string detail = e.TryGetProperty("description", out var d) ? d.ToString() : "";
            var reading = new Reading(title, detail, "", false, 0);
            var ev = new HudEvent(Math.Max(0, start), reading, Source);
            ev.Observe(Math.Min(video.Duration, end), reading);
            events.Add(ev);
        }
        return events.OrderBy(e => e.Start).ToList();
    }

    public static ScanResult Combine(ScanResult scan, IEnumerable<HudEvent> steam) =>
        scan with { Events = scan.Events.Where(e => e.Source != Source).Concat(steam).OrderBy(e => e.Start).ToList() };
}
