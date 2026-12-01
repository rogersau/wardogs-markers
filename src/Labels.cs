using System.Text.RegularExpressions;
using Windows.Media.Ocr;

namespace WardogsMarkers;

internal record Reading(string Label, string Raw, string Reward, bool Known, double Y, bool Flash = false, bool Exact = true, bool FromRetry = false);
internal static partial class Labels
{
    private static readonly Dictionary<string, string> Lookup = Catalogue.OcrLabels.ToDictionary(Key);

    private static string Key(string value) => Regex.Replace(value.ToUpperInvariant(), "[^A-Z0-9]", "");

    [GeneratedRegex(@"(?:[+−–-]?\s*\$\s*\d+(?:\s*[,.]\s*\d+)*(?![\d,.])|[+−–-]?\s*\d[\d,.]*\s*X\s*P)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RewardPattern();

    private static int Distance(string a, string b)
    {
        Span<int> row = stackalloc int[b.Length + 1];
        for (int i = 0; i < row.Length; i++) row[i] = i;
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j < row.Length; j++)
            {
                int old = row[j];
                row[j] = Math.Min(diagonal + (a[i - 1] == b[j - 1] ? 0 : 1), Math.Min(old, row[j - 1]) + 1);
                diagonal = old;
            }
        }
        return row[^1];
    }

    public static Reading? Parse(string raw, double y)
    {
        var reward = RewardPattern().Match(raw);
        string label = (reward.Success ? raw[..reward.Index] : raw).Trim(' ', '|', '^', '+', '•', '-', '▲');
        // Some frames flash the amount or render the currency sign like an S or 5.
        // Accept a complete catalogue prefix before an amount-shaped suffix.
        var suffix = Regex.Match(label, @"\s+(?=[^A-Za-z]*[\d$]|[+*•.][S$]|[S$]\d)[^ ]*(?:\s+[^ ]{1,4}){0,2}$", RegexOptions.IgnoreCase);
        if (suffix.Success && Lookup.ContainsKey(Key(label[..suffix.Index]))) label = label[..suffix.Index];
        if (label.StartsWith("TIP ", StringComparison.OrdinalIgnoreCase) && reward.Success) label = "TIP";
        string amount = reward.Value.Trim();
        // OCR can read the thousands separator as a colon. Reject the partial
        // amount when digits follow, so a later clean read can win the vote.
        if (amount.Contains('$') && Regex.IsMatch(raw[(reward.Index + reward.Length)..], @"^\s*[:;]\s*\d")) amount = "";
        string key = Key(label);
        if (key.Length == 0 && amount.Contains('$') && HudEvent.Normalized(amount).Length != 0)
            return new("", raw, amount, false, y);
        if (key.Length < 3 || key.Length > 60) return null;
        string? best = Lookup.GetValueOrDefault(key);
        if (best == null && key.Length >= 8)
        {
            var suffixes = Lookup.Where(p => p.Key.Length > key.Length && p.Key.EndsWith(key, StringComparison.Ordinal)).Take(2).ToArray();
            if (suffixes.Length == 1 && suffixes[0].Key.Length - key.Length <= 5) best = suffixes[0].Value;
            else if (suffixes.Length > 0) return null;
        }
        if (best == null)
        {
            int limit = Math.Min(3, key.Length / 6);
            int min = limit + 1;
            foreach (var pair in Lookup)
            {
                if (Math.Abs(pair.Key.Length - key.Length) > limit) continue;
                int d = Distance(key, pair.Key);
                if (d < min) { min = d; best = pair.Value; }
                else if (d == min) best = null;
            }
        }
        if (best == null && (!reward.Success || !Regex.IsMatch(label, @"^[A-Z][A-Z '\-]{2,45}$"))) return null;
        return new(best ?? label, raw, amount, best != null, y, Exact: best != null && Key(best) == key);
    }

    public static List<Reading> Read(OcrResult result)
    {
        // Windows OCR can put the amount and label on separate lines or join adjacent rows.
        var rows = new List<List<OcrWord>>();
        foreach (var word in result.Lines.SelectMany(line => line.Words).OrderBy(w => w.BoundingRect.Y + w.BoundingRect.Height / 2))
        {
            var box = word.BoundingRect;
            if (box.Height < 9 || box.Height > 41) continue;
            double y = box.Y + box.Height / 2;
            var row = rows.LastOrDefault();
            if (row == null || Math.Abs(y - (row[0].BoundingRect.Y + row[0].BoundingRect.Height / 2)) > 12)
                rows.Add(row = []);
            row.Add(word);
        }
        var readings = new List<Reading>();
        foreach (var row in rows)
        {
            row.Sort((a, b) => a.BoundingRect.X.CompareTo(b.BoundingRect.X));
            // Discard scene text separated from the right-aligned notification by a large gap.
            int start = 0;
            for (int i = 1; i < row.Count; i++)
                if (row[i].BoundingRect.Left - row[i - 1].BoundingRect.Right > 55) start = i;
            var words = row.Skip(start).ToList();
            if (words[^1].BoundingRect.Right < Scanner.Width - 220) continue;
            string raw = string.Join(' ', words.Select(w => w.Text));
            var hit = Parse(raw, words[0].BoundingRect.Y + words[0].BoundingRect.Height / 2);
            if (hit != null) readings.Add(hit);
        }
        return readings;
    }
}

internal sealed class HudEvent(double start, Reading read, string source = "HUD")
{
    private readonly Dictionary<string, int> votes = [];
    public string Source { get; } = source;
    public double Start { get; } = start;
    public double End { get; private set; } = start;
    public double LastVisible { get; private set; }
    public Reading First { get; } = read;
    public int Samples { get; private set; }
    public string Cash { get; private set; } = "";
    public string Xp { get; private set; } = "";
    public List<(double Time, Reading Read)> History { get; } = [];

    public void Observe(double time, Reading reading, double? visibleTime = null)
    {
        End = time;
        LastVisible = visibleTime ?? time;
        Samples++;
        History.Add((time, reading));
        string reward = Normalized(reading.Reward);
        if (reward.Length == 0) return;
        int count = votes.GetValueOrDefault(reward) + 1;
        votes[reward] = count;
        if (reward.Contains('$'))
        {
            if (count > votes.GetValueOrDefault(Cash)) Cash = reward;
        }
        else if (count > votes.GetValueOrDefault(Xp)) Xp = reward;
    }

    public void ReleaseEvidence()
    {
        History.Clear();
        History.TrimExcess();
        votes.Clear();
        votes.TrimExcess();
    }

    internal static string Normalized(string text)
    {
        string value = text.Replace(" ", "").Replace("−", "-").Replace("–", "-").TrimStart('+').ToUpperInvariant();
        if (value.Contains('$'))
        {
            if (!Regex.IsMatch(value, @"^-?\$\d+(?:[.,]\d{3})*(?:\.\d{2})?$")) return "";
            if (Regex.IsMatch(value, @"\.\d{3}$")) value = value.Replace('.', ',');
        }
        return value;
    }
}

internal sealed class Tracker(double fps)
{
    public List<HudEvent> Events { get; } = [];
    private readonly List<HudEvent> active = [];
    private double lastFrame, menuTime;
    public void Add(double time, List<Reading> readings, bool menu = false)
    {
        // The game can freeze a notification beneath an open menu and resume
        // it when the menu closes. Keep its real timestamps in the export.
        if (menu && readings.Count == 0) menuTime += time - lastFrame;
        lastFrame = time;
        double visibleTime = time - menuTime;
        active.RemoveAll(e => visibleTime - e.LastVisible > 6 || time - e.End > 20);
        var available = new List<HudEvent>(active);
        foreach (var read in readings)
        {
            if (read.Label.Length == 0) continue;
            // Consume one instance per visible row, including simultaneous identical labels.
            string reward = HudEvent.Normalized(read.Reward);
            var e = available.Where(a => a.First.Label == read.Label &&
                    (time - a.End <= Math.Max(2.5, 2 / fps) || Reappears(a, read, reward, visibleTime)))
                .OrderByDescending(a => reward.Length > 0 && (a.Cash == reward || a.Xp == reward))
                .ThenBy(a => Math.Abs(a.History[^1].Read.Y - read.Y)).FirstOrDefault();
            if (e == null) { e = new(time, read); active.Add(e); Events.Add(e); }
            else available.Remove(e);
            e.Observe(time, read, visibleTime);
        }
        foreach (var read in readings)
        {
            if (read.Label.Length != 0) continue;
            // Text over moving scenery can alternate between label-only and
            // cash-only reads. Attach the amount only to a recent cash flash
            // in the same slot, and never use it to start an event.
            var matches = active.Where(e => e.First.Known && e.Cash.Length == 0 && e.Xp.Length == 0 &&
                time - e.End <= 0.5 && e.History[^1].Read.Flash &&
                Math.Abs(e.History[^1].Read.Y - read.Y) < HudReader.OcrRowTolerance).Take(2).ToArray();
            if (matches.Length == 1)
            {
                var match = matches[0];
                match.Observe(time, read with { Label = match.First.Label, Y = match.History[^1].Read.Y }, visibleTime);
            }
        }
    }

    private static bool Reappears(HudEvent e, Reading read, string reward, double visibleTime)
    {
        if (!read.Known || !read.Exact || read.Flash || !reward.EndsWith("XP", StringComparison.Ordinal)) return false;
        double gap = visibleTime - e.LastVisible;
        bool sameXp = e.Xp == reward && gap <= 4;
        bool cashThenXp = e.Xp.Length == 0 && e.Cash.Length != 0 && Catalogue.Group(read.Label) == "Kills" && gap <= 6;
        double rise = e.History[^1].Read.Y - read.Y;
        return (sameXp || cashThenXp) && (Math.Abs(rise) < 14 || Math.Abs(rise - HudReader.RowSpacing) < 14);
    }

    public List<HudEvent> Finish()
    {
        var output = new List<HudEvent>();
        var neighbors = new List<HudEvent>();
        int next = 0;
        foreach (var track in Events)
        {
            neighbors.RemoveAll(e => e.End < track.Start - 2.5);
            while (next < Events.Count && Events[next].Start <= track.Start + 2.5) neighbors.Add(Events[next++]);
            // A contrast-only glimpse can misread the cash flash. Require a
            // second sighting before it becomes a separate timeline event.
            if (track.Samples == 1 && track.First.FromRetry) continue;
            if (track.Samples < 2 && (!track.First.Known || ((track.First.Label.Length <= 4 || !track.First.Exact) && track.Cash.Length + track.Xp.Length == 0))) continue;
            if (!track.First.Known && neighbors.Any(other => other.First.Known &&
                other.First.Label.Replace(" ", "").EndsWith(track.First.Label.Replace(" ", ""), StringComparison.Ordinal) &&
                other.History.Any(o => Math.Abs(o.Time - track.Start) < 2.5 && Math.Abs(o.Read.Y - track.First.Y) < 16))) continue;
            var h = track.History;
            // Truncated labels can accompany their complete reading on neighbouring samples.
            if (neighbors.Any(other => other != track && other.Samples > track.Samples && other.First.Known &&
                other.Start <= track.Start + 0.5 && other.End >= track.End - 0.5 &&
                other.First.Label.EndsWith(" " + track.First.Label, StringComparison.Ordinal) &&
                other.History.Any(o => Math.Abs(o.Time - track.Start) < 1 && Math.Abs(o.Read.Y - track.First.Y) < 14))) continue;
            int begin = 0;
            double lastFlash = double.NegativeInfinity;
            var segment = new HudEvent(track.Start, track.First);
            for (int i = 0; i < h.Count; i++)
            {
                var (t, r) = h[i];
                var amount = HudEvent.Normalized(r.Reward);
                bool xp = amount.EndsWith("XP");
                // A new payout or two consistent new XP readings distinguish consecutive
                // same-label awards across a hard edit or uninterrupted reward feed.
                bool freshFlash = r.Flash && t - segment.Start > 3.5 && t - lastFlash > 2;
                if (r.Flash) lastFlash = t;
                if (freshFlash || (i >= begin + 2 && amount.Length > 0 && segment.Xp.Length > 0 &&
                    (!xp || amount != segment.Xp) && i + 1 < h.Count &&
                    HudEvent.Normalized(h[i + 1].Read.Reward) == amount))
                {
                    output.Add(segment);
                    segment = new(t, r);
                    begin = i;
                }
                segment.Observe(t, r);
            }
            output.Add(segment);
        }
        foreach (var e in output) e.ReleaseEvidence();
        return output.OrderBy(e => e.Start).ToList();
    }
}
