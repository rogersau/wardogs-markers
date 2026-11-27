using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace WardogsMarkers;

internal sealed class EnglishOcr
{
    public static OcrEngine? TryCreate() => OcrEngine.TryCreateFromLanguage(new Language("en"));
    private readonly OcrEngine engine = TryCreate() ?? throw new InvalidOperationException(
        "Install English OCR in Windows Settings > Time & language > Language options.");

    public async Task<OcrResult> Read(byte[] gray, int width, int height)
    {
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(gray.AsBuffer(0, width * height), BitmapPixelFormat.Gray8, width, height);
        return await engine.RecognizeAsync(bitmap);
    }
}
