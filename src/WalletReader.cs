using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace WardogsScanner;

internal sealed record BalancePoint(double Time, long Balance, double LastSeen);

// A run represents repeated sightings of the same wallet balance. Keep the first
// timestamp for each change and the last sighting to expose periods of missing HUD.
internal sealed class BalanceTracker
{
    public List<BalancePoint> Points { get; } = [];
    private long? candidate;
    private double first, last;
    private int reads;

    // Gameplay and menu coordinates below are measured on a 1080p frame.
    // The decoder normalizes both layouts before reading either wallet.
    private const int TextTop = 18, TextHeight = 34, Zoom = 2;
    // Right edge of the last digit relative to its crop, before OCR enlargement.
    private const int GameMinInset = 23, GameMaxInset = 36, MenuMinInset = 2, MenuMaxInset = 14;
    private readonly EnglishOcr engine = new();
    private readonly byte[] magnified = new byte[WalletReader.Width * TextHeight * Zoom * Zoom];
    private double lastOcr = double.NegativeInfinity;

    public async Task Observe(byte[] frame, int offset, int stride, double time, Action<double, string>? trace)
    {
        int gameOffset = offset + WalletReader.StripWidth - WalletReader.Width;
        var menu = WalletReader.MenuWallet(frame.AsSpan(offset), stride);
        long? shape = menu.HasValue ? null : WalletReader.Read(frame.AsSpan(gameOffset), stride);
        bool established = shape.HasValue && Points.Count > 0 && Points[^1].Balance == shape && time - Points[^1].LastSeen <= 2;
        if (established && time - lastOcr < 3)
        {
            Record(time, shape!.Value, true);
            return;
        }
        if (shape == null && time - lastOcr < 0.45) return;
        long? ocr = menu is { } box
            ? await ReadText(frame, offset + box.Left, stride, box.Width, MenuMinInset, MenuMaxInset)
            : await ReadText(frame, gameOffset, stride, WalletReader.Width, GameMinInset, GameMaxInset);
        lastOcr = time;
        trace?.Invoke(time, $"Wallet glyphs {shape} OCR {ocr}");
        // New balances need agreement across time. A change supported by just
        // one reader requires three actual OCR observations of the same string.
        if (ocr.HasValue) Record(time, ocr.Value, ocr == shape);
    }

    private async Task<long?> ReadText(byte[] frame, int offset, int stride, int cropWidth, int minInset, int maxInset)
    {
        int width = cropWidth * Zoom;
        const int height = TextHeight * Zoom;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) magnified[y * width + x] = frame[offset + (TextTop + y / Zoom) * stride + x / Zoom];
        var result = await engine.Read(magnified, width, height);
        var words = result.Lines.SelectMany(l => l.Words).Where(w => w.BoundingRect.Height is >= 16 and <= 49)
            .OrderBy(w => w.BoundingRect.X).ToArray();
        if (words.Length == 0 || words[^1].BoundingRect.Right < width - maxInset * Zoom || words[^1].BoundingRect.Right > width - minInset * Zoom) return null;
        string row = string.Concat(words.Select(w => w.Text)).Replace(" ", "");
        int dollar = row.LastIndexOf('$');
        if (dollar < 0) return null;
        var value = WalletReader.Parse(row.AsSpan(dollar));
        return dollar > 0 && row[dollar - 1] is '-' or '−' ? -value : value;
    }

    private void Record(double time, long value, bool corroborated)
    {
        if (value != candidate || time - last > 2)
        {
            candidate = value;
            first = time;
            reads = 0;
        }
        last = time;
        if (++reads < (corroborated ? 2 : 3)) return;
        if (Points.Count == 0 || Points[^1].Balance != value || first - Points[^1].LastSeen > 3)
            Points.Add(new(first, value, time));
        else
            Points[^1] = Points[^1] with { LastSeen = time };
    }
}
// The English wallet uses fixed-height numerals and right alignment. Match the
// glyphs against small intensity templates measured from the recorded HUD.
// Subtract the box background per column before comparing anti-aliased strokes.
internal static partial class WalletReader
{
    public const int Width = 190, StripWidth = 350, Height = 56;
    // If the HUD font changes, measure the text bounds in a normalized crop.
    // Each wallet-glyphs.txt row stores a symbol, its width and 8x19 ink samples.
    // Windows OCR also reads amounts when a glyph no longer matches a template.
    private const int GlyphTop = 26, RightInset = 30;
    private const int GlyphRows = 19, GlyphCols = 8, GlyphSize = GlyphRows * GlyphCols;
    private sealed record Glyph(char Symbol, int Width, byte[] Ink);
    private static readonly Glyph[] Templates = Load();
    [GeneratedRegex(@"^\$(?:0|[1-9][0-9]{0,2}(?:,[0-9]{3})*)$")]
    private static partial Regex Amount();

    internal static long? Parse(ReadOnlySpan<char> number)
    {
        if (!Amount().IsMatch(number)) return null;
        return long.TryParse(number[1..], NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out long balance) ? balance : null;
    }

    private static Glyph[] Load()
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("WardogsScanner.wallet-glyphs.txt")!;
        using var reader = new StreamReader(resource);
        var glyphs = new List<Glyph>();
        while (reader.ReadLine() is string line)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var ink = string.Concat(fields.Skip(2)).Select(c => (byte)Convert.ToInt32(c.ToString(), 16)).ToArray();
            if (ink.Length != GlyphSize) throw new InvalidDataException("Invalid wallet glyph.");
            glyphs.Add(new(fields[0][0], int.Parse(fields[1], CultureInfo.InvariantCulture), ink));
        }
        return glyphs.ToArray();
    }

    // The menu places a token counter after the cash balance. Identify the
    // borders of both boxes so OCR receives only the wallet's interior.
    internal static (int Left, int Width)? MenuWallet(ReadOnlySpan<byte> pixels, int stride)
    {
        int tokenRight = FindBorder(pixels, stride, StripWidth - 45, StripWidth - 54);
        if (tokenRight < 0) return null;
        int tokenLeft = FindBorder(pixels, stride, tokenRight - 44, tokenRight - 132);
        if (tokenLeft < 0) return null;
        int walletRight = FindBorder(pixels, stride, tokenLeft - 5, tokenLeft - 12);
        if (walletRight < 0) return null;
        int walletLeft = FindBorder(pixels, stride, walletRight - 27, Math.Max(3, walletRight - 164));
        return walletLeft < 0 ? null : (walletLeft + 2, walletRight - walletLeft - 3);
    }

    private static int FindBorder(ReadOnlySpan<byte> pixels, int stride, int from, int to)
    {
        for (int x = from; x >= to; x--)
        {
            bool edge = true;
            for (int y = 19; y <= 43; y += 12)
            {
                int i = y * stride + x;
                if (pixels[i] - Math.Max(pixels[i - 3], pixels[i + 3]) < 17) { edge = false; break; }
            }
            if (edge) return x;
        }
        return -1;
    }

    public static long? Read(ReadOnlySpan<byte> pixels, int stride)
    {
        Span<byte> ink = stackalloc byte[GlyphRows * Width];
        Span<byte> columns = stackalloc byte[Width];
        Span<int> histogram = stackalloc int[256];
        columns.Clear();
        histogram.Clear();
        for (int x = 0; x < Width - 20; x++)
        {
            int background = (pixels[(GlyphTop - 3) * stride + x] + pixels[(GlyphTop + GlyphRows + 1) * stride + x]) / 2;
            for (int y = 0; y < GlyphRows; y++)
            {
                byte light = (byte)Math.Max(0, pixels[(GlyphTop + y) * stride + x] - background);
                ink[y * Width + x] = light;
                columns[x] = Math.Max(columns[x], light);
                if (x is >= 120 and < 161) histogram[light]++;
            }
        }
        int peak = 255, count = histogram[peak];
        while (peak > 0 && count < 45) count += histogram[--peak];
        if (peak < 18) return null;
        int threshold = Math.Max(12, peak * 29 / 100);
        int right = Width - RightInset + 4;
        while (right >= Width - RightInset - 4 && columns[right] <= threshold) right--;
        if (right < Width - RightInset - 4) return null;
        Span<char> text = stackalloc char[20];
        int pos = text.Length;
        while (right >= 0 && pos > 0)
        {
            int left = right;
            while (left > 0 && columns[left - 1] > threshold) left--;
            int width = right - left + 1;
            if (width > 12) return null;
            char symbol = Match(ink, left, width, peak);
            if (symbol == '\0') return null;
            text[--pos] = symbol;
            if (symbol == '$')
            {
                var value = Parse(text[pos..]);
                int end = left - 1;
                while (end >= 0 && columns[end] <= threshold) end--;
                if (end < 0 || left - end > 5) return value;
                int start = end;
                while (start > 0 && columns[start - 1] > threshold) start--;
                if (end - start is < 2 or > 10) return value;
                int upper = GlyphRows, lower = -1;
                for (int y = 0; y < GlyphRows; y++)
                    for (int x = start; x <= end; x++)
                        if (ink[y * Width + x] > threshold) { upper = Math.Min(upper, y); lower = y; }
                return upper >= 5 && lower <= 13 && lower - upper <= 3 ? -value : value;
            }
            right = left - 1;
            while (right >= 0 && columns[right] <= threshold) right--;
            if (left - right > 10) break;
        }
        return null;
    }

    private static char Match(ReadOnlySpan<byte> ink, int left, int width, int peak)
    {
        Span<byte> normalized = stackalloc byte[GlyphSize];
        for (int y = 0; y < GlyphRows; y++)
            for (int x = 0; x < GlyphCols; x++)
                normalized[y * GlyphCols + x] = (byte)Math.Min(15, (ink[y * Width + left + (2 * x + 1) * width / (2 * GlyphCols)] * 15 + peak / 2) / peak);
        Span<int> scores = stackalloc int[128];
        scores.Fill(int.MaxValue);
        foreach (var glyph in Templates)
        {
            int difference = Math.Abs(width - glyph.Width);
            if (difference > 2) continue;
            int score = difference * GlyphSize / 3;
            for (int i = 0; i < GlyphSize; i++) score += Math.Abs(normalized[i] - glyph.Ink[i]);
            scores[glyph.Symbol] = Math.Min(scores[glyph.Symbol], score);
        }
        int best = int.MaxValue, next = int.MaxValue;
        char result = '\0';
        foreach (char c in "$,0123456789")
        {
            int score = scores[c];
            if (score < best) { next = best; best = score; result = c; }
            else if (score < next) next = score;
        }
        return best <= 2.6 * GlyphSize && next - best >= 0.32 * GlyphSize ? result : '\0';
    }
}
