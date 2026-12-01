using System.Numerics;
using System.Runtime.Intrinsics;

namespace WardogsMarkers;

internal sealed class HudReader
{
    private const int W = Scanner.Width, H = Scanner.Height;
    // Reward row centers in the 2x OCR crop. Ignore scenery between HUD slots.
    private const double FirstRow = 26;
    internal const double RowSpacing = 41.8;
    internal const int OcrRowTolerance = 26;
    private readonly EnglishOcr ocr = new();
    private const int RowHeight = 48;
    private readonly byte[] row = new byte[W * RowHeight];

    private static List<int> Centers(byte[] image)
    {
        const int h = H / 2;
        Span<int> edges = stackalloc int[h];
        Span<int> scores = stackalloc int[h];
        for (int row = 0; row < h; row++)
        {
            int count = 0;
            int at = row * 2 * W + 6, end = (row * 2 + 1) * W - 70;
            if (Vector256.IsHardwareAccelerated)
            {
                var brightness = Vector256.Create((byte)125);
                var contrast = Vector256.Create((byte)34);
                for (; at <= end - Vector256<byte>.Count; at += Vector256<byte>.Count)
                {
                    var pixels = Vector256.LoadUnsafe(ref image[at]);
                    var background = Vector256.Min(Vector256.LoadUnsafe(ref image[at - 4]), Vector256.LoadUnsafe(ref image[at + 4]));
                    // The brightness mask rules out byte underflow in the subtraction.
                    var stroke = Vector256.GreaterThan(pixels, brightness) & Vector256.LessThan(background, pixels - contrast);
                    count += BitOperations.PopCount(stroke.ExtractMostSignificantBits() & 0x55555555u);
                }
            }
            for (; at < end; at += 2)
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

    private async Task<Reading?> ReadFaintRow(byte[] pixels, int center)
    {
        // Interpolate across textured scenery. A minimum works better on a
        // flat background but leaves strokes from branches and other clutter.
        int above = (center - 14) * W, below = (center + 14) * W;
        int low = 255, high = 0;
        for (int x = 8; x < W - 72; x += 16)
        {
            low = Math.Min(low, pixels[above + x]);
            high = Math.Max(high, pixels[above + x]);
        }
        bool textured = high - low > 32;
        Span<int> bg = stackalloc int[W];
        for (int x = 4; x < W - 72; x++)
        {
            int top = pixels[above + x], bottom = pixels[below + x];
            bg[x] = textured ? (top + bottom) / 2 + 10 : Math.Min(top, bottom);
        }
        for (int dy = -13; dy <= 13; dy++)
        {
            int src = (center + dy) * W, dest = (RowHeight / 2 + dy) * W;
            for (int x = 4; x < W - 72; x++)
                row[dest + x] = (byte)Math.Clamp(3 * (pixels[src + x] - bg[x]), 0, 255);
        }
        var retry = Labels.Read(await ocr.Read(row, W, RowHeight));
        return retry.FirstOrDefault(r => r.Known) is { } hit ? hit with { Y = center, FromRetry = true } : null;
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
        var centers = Centers(pixels);
        if (centers.Count == 0) return [];
        int bottom = Math.Min(H, centers[^1] * 2 + 45);
        var result = await ocr.Read(pixels, W, bottom);
        trace?.Invoke(time, "OCR " + string.Join(" | ", result.Lines.Select(line => line.Text)));
        var primary = Labels.Read(result);
        foreach (int center in centers)
        {
            int y = center * 2;
            if (Math.Abs(Math.IEEERemainder(y - FirstRow, RowSpacing)) >= 7 || primary.Any(r => r.Label.Length != 0 && Math.Abs(r.Y - y) < 16)) continue;
            if (await ReadFaintRow(pixels, y) is not { } hit) continue;
            // A bad vertical box on the first pass can put the same text
            // between two slots. Keep its amount and use the isolated row's Y.
            int duplicate = primary.FindIndex(r => r.Label == hit.Label && Math.Abs(r.Y - y) < OcrRowTolerance);
            if (duplicate >= 0) primary[duplicate] = primary[duplicate] with { Y = y };
            else primary.Add(hit);
        }
        var readings = primary.Select(r => r with { Flash = PayoutFlash(pixels, r.Y) }).OrderBy(r => r.Y).ToList();
        trace?.Invoke(time, string.Join(" | ", readings.Select(r => $"{r.Raw} [y={r.Y} flash={r.Flash}]")));
        return readings;
    }
}
