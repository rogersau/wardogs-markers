using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace WardogsScanner;

// Each worker owns its OCR engine and a small, short-lived cache of HUD rows.
// Compare glyph strokes across the full label AND amount so stacked, changing
// or newly prefixed notifications still reach OCR.
internal sealed class HudReader(OcrEngine engine)
{
    private const int W = Scanner.Width, H = Scanner.Height;
    private const int Band = 48, Words = 6, Rows = 11;
    private sealed record Cached(ulong[] Bits, Reading Read, double Time);
    private readonly List<Cached> cache = [];
    private readonly byte[] atlas = new byte[W * Band * 20];

    private static List<int> Centers(byte[] image)
    {
        const int h = H / 2;
        Span<int> edges = stackalloc int[h];
        Span<int> scores = stackalloc int[h];
        for (int row = 0; row < h; row++)
        {
            int count = 0;
            for (int at = row * 2 * W + 6; at < (row * 2 + 1) * W - 70; at += 2)
                if (image[at] > 125 && image[at] - Math.Min(image[at - 4], image[at + 4]) > 34) count++;
            edges[row] = count;
        }
        for (int y = 7; y < h - 7; y++)
        {
            int inside = edges[y - 3] + edges[y - 2] + edges[y - 1] + edges[y] + edges[y + 1] + edges[y + 2] + edges[y + 3];
            int outside = edges[y - 7] + edges[y - 6] + edges[y + 6] + edges[y + 7];
            scores[y] = inside * 4 - outside * 7;
        }
        List<int> centers = [];
        for (int y = 7; y < h - 7; y++)
        {
            if (scores[y] < 125) continue;
            if (centers.Count == 0 || y - centers[^1] >= 11) centers.Add(y);
            else if (scores[y] > scores[centers[^1]]) centers[^1] = y;
        }
        return centers;
    }

    private static ulong[] Strokes(byte[] image, int center)
    {
        var bits = new ulong[Rows * Words];
        for (int y = 0; y < Rows; y++)
        {
            int start = (center - Rows / 2 + y) * 2 * W + 4;
            for (int x = 0; x < 64 * Words; x++)
            {
                int at = start + 2 * x;
                if (image[at] > 130 && image[at] - Math.Min(image[at - 4], image[at + 4]) > 40)
                    bits[y * Words + x / 64] |= 1UL << (x % 64);
            }
        }
        return bits;
    }

    private static bool Same(ulong[] a, ulong[] b)
    {
        int changes = 0, ink = 0;
        for (int i = 0; i < a.Length; i++)
        {
            changes += BitOperations.PopCount(a[i] ^ b[i]);
            ink += BitOperations.PopCount(a[i] | b[i]);
        }
        return ink >= 70 && changes * 14 <= ink;
    }

    private static bool PayoutFlash(byte[] pixels, double center)
    {
        // The initial cash animation draws a bright rectangle around the amount.
        // Both horizontal borders distinguish it from white text on a bright sky.
        for (int y = Math.Max(23, (int)center - 6); y <= Math.Min(H - 24, (int)center + 6); y += 2)
        {
            int bright = 0;
            for (int x = W - 137; x < W - 92; x += 2)
            {
                int top = pixels[(y - 12) * W + x], bottom = pixels[(y + 11) * W + x];
                if (top > 200 && bottom > 195 && top - pixels[(y - 22) * W + x] > 40 &&
                    bottom - pixels[(y + 22) * W + x] > 40) bright++;
            }
            if (bright >= 17) return true;
        }
        return false;
    }
    public async Task<List<Reading>> Read(byte[] pixels, double time, Action<double, string>? trace)
    {
        cache.RemoveAll(c => time - c.Time > 2);
        var hits = new List<Reading>();
        var novel = new List<(int Center, ulong[] Bits)>();
        foreach (int center in Centers(pixels))
        {
            var bits = Strokes(pixels, center);
            var match = cache.FindLast(c => Same(c.Bits, bits));
            if (match != null) hits.Add(match.Read with { Y = center * 2 });
            else novel.Add((center, bits));
        }
        if (novel.Count == 0) return hits.Select(h => h with { Flash = PayoutFlash(pixels, h.Y) }).OrderBy(h => h.Y).ToList();
        int bottom = Math.Min(H, novel.Max(n => n.Center) * 2 + 45);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(0, bottom * W), BitmapPixelFormat.Gray8, W, bottom);
        var result = await engine.RecognizeAsync(bitmap);

        trace?.Invoke(time, "OCR " + string.Join(" | ", result.Lines.Select(x => x.Text)));
        var primary = Labels.Read(result);
        foreach (var hit in hits)
            if (!primary.Any(r => Math.Abs(r.Y - hit.Y) < 15)) primary.Add(hit);
        var retry = new List<int>();
        foreach (var (center, bits) in novel)
        {
            var placed = primary.Find(r => Math.Abs(r.Y - center * 2) < 15);
            if (placed is { Known: true } && placed.Reward.Length > 0) cache.Add(new(bits, placed, time));
            else if (placed == null && Math.Abs(Math.IEEERemainder(center - 13, 20.9)) < 3.5)
                retry.Add(center);
        }
        if (retry.Count > 0)
        {
            // A second polarity/contrast pass is restricted to unread notification slots.
            int height = retry.Count * Band;
            Array.Clear(atlas, 0, height * W);
            for (int i = 0; i < retry.Count; i++)
            {
                int center = retry[i] * 2;
                for (int dy = -13; dy <= 13; dy++)
                {
                    int src = (center + dy) * W, dest = (i * Band + Band / 2 + dy) * W;
                    for (int x = 4; x < W - 72; x++)
                    {
                        int bg = Math.Min(pixels[(center - 14) * W + x], pixels[(center + 14) * W + x]);
                        atlas[dest + x] = (byte)Math.Clamp((pixels[src + x] - bg) * 3, 0, 255);
                    }
                }
            }
            using var enhanced = SoftwareBitmap.CreateCopyFromBuffer(atlas.AsBuffer(0, height * W), BitmapPixelFormat.Gray8, W, height);
            foreach (var r in Labels.Read(await engine.RecognizeAsync(enhanced)))
            {
                int slot = Math.Clamp((int)(r.Y / Band), 0, retry.Count - 1);
                double y = retry[slot] * 2;
                if (r.Known && !primary.Any(p => Math.Abs(p.Y - y) < 16)) primary.Add(r with { Y = y });
            }
        }
        trace?.Invoke(time, string.Join(" | ", primary.Select(r => $"{r.Raw} [y={r.Y} flash={PayoutFlash(pixels, r.Y)}]")));
        return primary.Select(h => h with { Flash = PayoutFlash(pixels, h.Y) }).OrderBy(h => h.Y).ToList();
    }
}
