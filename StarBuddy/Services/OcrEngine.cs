using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace StarBuddy.Services;

/// <summary>
/// A single line of OCR text, with its vertical position on screen.
/// Y is in original image pixels — useful for ordering and grouping.
/// </summary>
public record OcrLine(string Text, float X, float Y);

public class OcrResult
{
    public List<OcrLine> Lines    { get; init; } = new();
    public string        FullText => string.Join("\n", Lines.Select(l => l.Text));
}

/// <summary>
/// Thin wrapper around Windows.Media.Ocr — built into Windows 10/11, no extra install needed.
/// </summary>
public sealed class OcrEngine
{
    private readonly Windows.Media.Ocr.OcrEngine _engine;

    public OcrEngine()
    {
        var lang = new Language("en-US");
        _engine = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(lang)
               ?? Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages()
               ?? throw new InvalidOperationException(
                      "Windows OCR engine unavailable. Ensure the English language pack is installed.");
        Logger.Info("OcrEngine initialised");
    }

    public async Task<OcrResult> RecognizeAsync(string imagePath)
    {
        Logger.Info($"Running OCR on {Path.GetFileName(imagePath)}");

        using var bitmap = new Bitmap(imagePath);
        using var sb     = await ToSoftwareBitmapAsync(bitmap);

        var result = await _engine.RecognizeAsync(sb);

        var lines = result.Lines
            .Select(l => new OcrLine(
                Text: l.Text,
                X:    l.Words.Count > 0 ? (float)l.Words[0].BoundingRect.X : 0f,
                Y:    l.Words.Count > 0 ? (float)l.Words[0].BoundingRect.Y : 0f))
            .OrderBy(l => l.Y)
            .ToList();

        Logger.Info($"OCR complete — {lines.Count} lines");
        foreach (var line in lines)
            Logger.Info($"  [x={line.X:F0} y={line.Y:F0}] {line.Text}");

        return new OcrResult { Lines = lines };
    }

    private static async Task<SoftwareBitmap> ToSoftwareBitmapAsync(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        ms.Position = 0;

        using var stream  = ms.AsRandomAccessStream();
        var       decoder = await BitmapDecoder.CreateAsync(stream);
        return await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied);
    }
}
