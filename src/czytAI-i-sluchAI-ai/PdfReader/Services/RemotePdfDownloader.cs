using System.IO;
using System.Net.Http;
using System.Text;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

/// <summary>A PDF downloaded into memory, ready for <see cref="PdfDocumentService.OpenFromMemory"/>.</summary>
/// <param name="Url">The address the user gave; identifies the document in the reader.</param>
/// <param name="DisplayName">File name from the server, or the last part of the address.</param>
public sealed record RemotePdf(byte[] Data, string Url, string DisplayName);

/// <summary>Bytes received so far, and the total when the server reported it.</summary>
public readonly record struct DownloadProgress(long BytesReceived, long? TotalBytes);

/// <summary>
/// Downloads a PDF from the internet into memory, never to disk, up to <see cref="MaxSizeBytes"/>.
/// </summary>
/// <remarks>
/// The limit is checked twice: against the size the server announces, before anything is
/// read, and against the bytes actually received, because a server may announce no size
/// or a wrong one. So no more than the limit is ever held in memory.
/// </remarks>
public static class RemotePdfDownloader
{
    /// <summary>Largest PDF accepted: fits ordinary books and articles, refuses huge files.</summary>
    public const long MaxSizeBytes = 100L * 1024 * 1024;

    // Starting buffer when the server does not announce the size; grows as needed.
    private const int InitialBufferSize = 1024 * 1024;

    // The PDF header may follow a little junk, but must start within the first 1024 bytes.
    private const int HeaderSearchLength = 1024;
    private static readonly byte[] PdfHeader = "%PDF-"u8.ToArray();

    // A slow connection may need minutes for 100 MB; the user can cancel at any time.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    static RemotePdfDownloader()
    {
        // Some servers refuse requests without a browser-like user agent.
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) czytAI-i-sluchAI");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/pdf,*/*;q=0.8");
    }

    /// <summary>
    /// Parses what the user typed or dropped as an http(s) address; null when it is not one.
    /// </summary>
    public static Uri? TryParseUrl(string? text)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
    }

    /// <summary>
    /// Downloads the PDF. Throws <see cref="RemotePdfException"/> with a message for the user
    /// when the download fails, is too large or is not a PDF.
    /// </summary>
    public static async Task<RemotePdf> DownloadAsync(Uri url, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new RemotePdfException($"Could not connect to the server: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RemotePdfException("The server did not respond in time.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new RemotePdfException($"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            long? announced = response.Content.Headers.ContentLength;
            if (announced > MaxSizeBytes)
            {
                throw new RemotePdfException(TooLargeMessage(announced.Value));
            }

            byte[] data;
            try
            {
                data = await ReadLimitedAsync(response.Content, announced, progress, cancellationToken);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RemotePdfException("The download took too long and was stopped.", ex);
            }
            catch (IOException ex)
            {
                throw new RemotePdfException($"The download was interrupted: {ex.Message}", ex);
            }

            if (!HasPdfHeader(data))
            {
                string? type = response.Content.Headers.ContentType?.MediaType;
                throw new RemotePdfException(type is "text/html"
                    ? "The address leads to a web page, not to a PDF file. Use the direct link to the file (often called \"download\")."
                    : "The downloaded file is not a PDF.");
            }

            return new RemotePdf(data, url.ToString(), GetDisplayName(response, url));
        }
    }

    /// <summary>Reads the body, never holding more than <see cref="MaxSizeBytes"/>.</summary>
    private static async Task<byte[]> ReadLimitedAsync(
        HttpContent content,
        long? announced,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken);

        // A known size lets the whole file go into one exact array, without copies. The size
        // is still not trusted: the buffer grows if more arrives, and never past the limit.
        // (MemoryStream is not used: it doubles its buffer, so near the limit it would hold
        // up to twice the limit while growing.)
        byte[] buffer = new byte[announced is > 0 ? (int)announced.Value : InitialBufferSize];
        int length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                if (buffer.Length >= MaxSizeBytes)
                {
                    // Full at the limit: one more byte means the file is too large.
                    if (await stream.ReadAsync(new byte[1], cancellationToken) > 0)
                    {
                        throw new RemotePdfException(TooLargeMessage(null));
                    }

                    break;
                }

                int newSize = (int)Math.Min(MaxSizeBytes, (long)buffer.Length * 2);
                Array.Resize(ref buffer, newSize);
            }

            int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            length += read;
            progress?.Report(new DownloadProgress(length, announced));
        }

        // PDFium needs an array of exactly the document's size; skip the copy when it already is.
        return length == buffer.Length ? buffer : buffer.AsSpan(0, length).ToArray();
    }

    private static bool HasPdfHeader(byte[] data) =>
        data.AsSpan(0, Math.Min(data.Length, HeaderSearchLength)).IndexOf(PdfHeader) >= 0;

    /// <summary>The server's file name if it gives one, else the address's last segment, else its host.</summary>
    private static string GetDisplayName(HttpResponseMessage response, Uri url)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        string? fromServer = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"', ' ');
        if (!string.IsNullOrWhiteSpace(fromServer))
        {
            return Path.GetFileName(fromServer);
        }

        // The final address after redirects often has the real file name.
        Uri finalUrl = response.RequestMessage?.RequestUri ?? url;
        string lastSegment = Uri.UnescapeDataString(finalUrl.Segments.LastOrDefault()?.Trim('/') ?? string.Empty);
        return lastSegment.Length > 0 ? lastSegment : finalUrl.Host;
    }

    private static string TooLargeMessage(long? size) =>
        new StringBuilder("The PDF is larger than the limit of ")
            .Append(MaxSizeBytes / (1024 * 1024)).Append(" MB")
            .Append(size is { } s ? $" ({s / (1024.0 * 1024):0.#} MB)" : string.Empty)
            .Append(". Download it and open it from disk instead.")
            .ToString();
}

/// <summary>A download problem with a message meant for the user.</summary>
public sealed class RemotePdfException : Exception
{
    public RemotePdfException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
