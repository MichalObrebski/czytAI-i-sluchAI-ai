using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tesseract;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Takes a screenshot of the primary monitor and extracts its text with Tesseract OCR.
/// </summary>
public sealed class ReadScreenTextTool : IAgentTool
{
    // Full screen of text can be very long; the limit keeps the model's context small.
    private const int MaxTextLength = 2500;

    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    // Tesseract language data is copied next to the executable at build time (see the .csproj).
    private static readonly string TessDataPath = Path.Combine(AppContext.BaseDirectory, "tessdata");

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    public string Name => "read_screen_text";

    public string Description => "Takes a screenshot of the primary monitor, extracts all visible text using OCR, and returns it.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new { },
        required = Array.Empty<string>()
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        // Screenshot and OCR take a noticeable amount of time, so they run on a worker thread
        // to keep the window responsive. Nothing here needs the UI thread.
        return Task.Run(() => ReadScreenText(cancellationToken), cancellationToken);
    }

    private static string ReadScreenText(CancellationToken cancellationToken)
    {
        try
        {
            string trainedDataFilePath = Path.Combine(TessDataPath, "eng.traineddata");
            if (!File.Exists(trainedDataFilePath))
            {
                return $"Configuration Error: The OCR language file was not found at {trainedDataFilePath}.";
            }

            byte[] screenshotPng = CapturePrimaryScreenAsPng();
            cancellationToken.ThrowIfCancellationRequested();

            using var engine = new TesseractEngine(TessDataPath, "eng", EngineMode.Default);
            using var image = Pix.LoadFromMemory(screenshotPng);
            using var page = engine.Process(image);

            string extractedText = page.GetText();
            if (string.IsNullOrWhiteSpace(extractedText))
            {
                return "Screenshot taken, but no readable text was found on the screen.";
            }

            if (extractedText.Length > MaxTextLength)
            {
                extractedText = extractedText[..MaxTextLength] + "\n...[Text truncated for length]";
            }

            return $"Here is the text currently visible on the user's screen:\n{extractedText}";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Failed to extract text from screen: {ex.Message}";
        }
    }

    private static byte[] CapturePrimaryScreenAsPng()
    {
        // GetSystemMetrics returns physical pixels (the app is DPI-aware), unlike WPF's
        // SystemParameters, which returns scaled units and would crop the screenshot
        // when Windows display scaling is above 100%.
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
