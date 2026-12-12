using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using Tesseract;

namespace czytAI_i_sluchAI_ai.Services.ScreenText;

/// <summary>
/// Takes a screenshot of the primary monitor and extracts its text with Tesseract OCR.
/// </summary>
public sealed class TesseractScreenTextReader : IScreenTextReader
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    // Tesseract language data is copied next to the executable at build time (see the .csproj).
    private static readonly string TessDataPath = Path.Combine(AppContext.BaseDirectory, "tessdata");

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    public Task<string> ReadAsync(CancellationToken cancellationToken)
    {
        // Screenshot and OCR take a noticeable amount of time, so they run on a worker thread
        // to keep the window responsive. Nothing here needs the UI thread.
        return Task.Run(() => ReadScreenText(cancellationToken), cancellationToken);
    }

    private static string ReadScreenText(CancellationToken cancellationToken)
    {
        string trainedDataFilePath = Path.Combine(TessDataPath, "eng.traineddata");
        if (!File.Exists(trainedDataFilePath))
        {
            throw new FileNotFoundException($"The OCR language file was not found at {trainedDataFilePath}.");
        }

        byte[] screenshotPng = CapturePrimaryScreenAsPng();
        cancellationToken.ThrowIfCancellationRequested();

        using var engine = new TesseractEngine(TessDataPath, "eng", EngineMode.Default);
        using var image = Pix.LoadFromMemory(screenshotPng);
        using var page = engine.Process(image);

        return page.GetText()?.Trim() ?? string.Empty;
    }

    private static byte[] CapturePrimaryScreenAsPng()
    {
        // GetSystemMetrics returns physical pixels because the app is DPI-aware (app.manifest),
        // unlike WPF's SystemParameters, which returns scaled units and would crop the
        // screenshot when Windows display scaling is above 100%.
        int width = GetSystemMetrics(SmCxScreen);
        int height = GetSystemMetrics(SmCyScreen);

        using var bitmap = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(0, 0, 0, 0, bitmap.Size, CopyPixelOperation.SourceCopy);
        }

        // Tesseract loads images from an encoded format, so the bitmap is saved as PNG.
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray();
    }
}
