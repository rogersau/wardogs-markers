namespace WardogsMarkers;

internal sealed class HudReader
{
    private const int W = Scanner.Width, H = Scanner.Height;
    // Reward row centers in the 2x OCR crop. Ignore scenery between HUD slots.
    private const double FirstRow = 26, RowSpacing = 41.8;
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

    private async Task<Reading?> ReadFaintRow(byte[] pixels, int center)
    {
        // Remove the scenery behind faint letters and leave padding for OCR.
        for (int dy = -13; dy <= 13; dy++)
        {
            int src = (center + dy) * W, dest = (RowHeight / 2 + dy) * W;
            for (int x = 4; x < W - 72; x++)
            {
                int background = Math.Min(pixels[(center - 14) * W + x], pixels[(center + 14) * W + x]);
                row[dest + x] = (byte)Math.Clamp(3 * (pixels[src + x] - background), 0, 255);
            }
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
            if (Math.Abs(Math.IEEERemainder(y - FirstRow, RowSpacing)) >= 7 || primary.Any(r => Math.Abs(r.Y - y) < 16)) continue;
            if (await ReadFaintRow(pixels, y) is { } hit) primary.Add(hit);
        }
        var readings = primary.Select(r => r with { Flash = PayoutFlash(pixels, r.Y) }).OrderBy(r => r.Y).ToList();
        trace?.Invoke(time, string.Join(" | ", readings.Select(r => $"{r.Raw} [y={r.Y} flash={r.Flash}]")));
        return readings;
    }
}
