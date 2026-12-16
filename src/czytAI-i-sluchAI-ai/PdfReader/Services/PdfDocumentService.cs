using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using czytAI_i_sluchAI_ai.PdfReader.Models;
using czytAI_i_sluchAI_ai.PdfReader.Native;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

/// <summary>
/// Thread-safe, high-level wrapper around PDFium for opening, rendering, searching,
/// selecting text, inspecting bookmarks/links, and reading metadata from PDF documents.
/// </summary>
public sealed class PdfDocumentService : IDisposable
{
    private const int CoordinateScale = 10000;
    private const int MaxRenderDimension = 8192;
    private const long MaxRenderPixels = 28_000_000;

    private static readonly object PdfiumLock = new();
    private static bool _libraryInitialized;

    private IntPtr _document = IntPtr.Zero;
    private string _filePath = string.Empty;
    private string _displayName = string.Empty;
    private List<PageMetrics> _pages = [];
    private bool _disposed;

    // Bytes of a document opened from memory, pinned because PDFium reads them until the
    // document is closed. Not allocated for documents opened from a file.
    private GCHandle _memoryHandle;
    private long _memoryLength;

    public bool IsOpen
    {
        get
        {
            lock (PdfiumLock)
            {
                return _document != IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// Where the open document came from: a full file path, or the URL of a document opened
    /// from memory (see <see cref="IsFromMemory"/>). Also the document's identity for the reader.
    /// </summary>
    public string FilePath => _filePath;

    /// <summary>Name to show for the document, e.g. in the title bar.</summary>
    public string DisplayName => _displayName;

    /// <summary>True when the document was opened from memory (downloaded), not from a file.</summary>
    public bool IsFromMemory
    {
        get
        {
            lock (PdfiumLock)
            {
                return _memoryHandle.IsAllocated;
            }
        }
    }

    public int PageCount => _pages.Count;
    public IReadOnlyList<PageMetrics> Pages => _pages;

    private static void EnsureLibraryInitializedLocked()
    {
        if (!_libraryInitialized)
        {
            PdfiumNative.FPDF_InitLibrary();
            _libraryInitialized = true;
        }
    }

    public PdfOpenResult Open(string filePath, string? password = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new PdfOpenResult(PdfOpenStatus.FileNotFound, "The specified PDF file could not be found.");
        }

        string fullPath = Path.GetFullPath(filePath);

        lock (PdfiumLock)
        {
            EnsureLibraryInitializedLocked();

            IntPtr newDoc = PdfiumNative.FPDF_LoadDocument(fullPath, password);
            if (newDoc == IntPtr.Zero)
            {
                return LoadErrorLocked(password);
            }

            AdoptDocumentLocked(newDoc, fullPath, Path.GetFileName(fullPath), default, 0);
            return new PdfOpenResult(PdfOpenStatus.Success);
        }
    }

    /// <summary>
    /// Opens a document held in memory, such as one downloaded from the internet, without
    /// writing it to disk. The array is pinned until the document is closed, and must not be
    /// changed afterwards.
    /// </summary>
    /// <param name="source">Where the bytes came from (the URL); becomes <see cref="FilePath"/>.</param>
    /// <param name="displayName">Name to show for the document.</param>
    public PdfOpenResult OpenFromMemory(byte[] data, string source, string displayName, string? password = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(data);

        if (data.Length == 0)
        {
            return new PdfOpenResult(PdfOpenStatus.InvalidFormat, "The downloaded document is empty.");
        }

        lock (PdfiumLock)
        {
            EnsureLibraryInitializedLocked();

            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            IntPtr newDoc = PdfiumNative.FPDF_LoadMemDocument64(handle.AddrOfPinnedObject(), (nuint)data.Length, password);
            if (newDoc == IntPtr.Zero)
            {
                PdfOpenResult error = LoadErrorLocked(password);
                handle.Free();
                return error;
            }

            AdoptDocumentLocked(newDoc, source, displayName, handle, data.Length);
            return new PdfOpenResult(PdfOpenStatus.Success);
        }
    }

    /// <summary>Describes why PDFium could not load a document; call right after the failed load.</summary>
    private static PdfOpenResult LoadErrorLocked(string? password)
    {
        uint err = PdfiumNative.FPDF_GetLastError();
        return err switch
        {
            PdfiumNative.FPDF_ERR_PASSWORD => new PdfOpenResult(
                PdfOpenStatus.PasswordRequired,
                string.IsNullOrEmpty(password)
                    ? "This PDF is password-protected."
                    : "Incorrect password. Please try again."),
            PdfiumNative.FPDF_ERR_FORMAT => new PdfOpenResult(
                PdfOpenStatus.InvalidFormat,
                "The file is not a valid PDF document or is corrupted."),
            PdfiumNative.FPDF_ERR_FILE => new PdfOpenResult(
                PdfOpenStatus.FileNotFound,
                "Could not open the PDF file. It may be locked or inaccessible."),
            PdfiumNative.FPDF_ERR_SECURITY => new PdfOpenResult(
                PdfOpenStatus.UnsupportedSecurity,
                "This PDF uses an unsupported security handler."),
            _ => new PdfOpenResult(
                PdfOpenStatus.UnknownError,
                $"Failed to open PDF (error code {err}).")
        };
    }

    /// <summary>
    /// Makes a freshly loaded document the open one: closes the previous one (and frees its
    /// memory), then reads the page metrics.
    /// </summary>
    /// <param name="memoryHandle">Pinned bytes of a document opened from memory; default for a file.</param>
    private void AdoptDocumentLocked(IntPtr newDoc, string source, string displayName, GCHandle memoryHandle, long memoryLength)
    {
        // Close any previously open document now that the new one succeeded.
        CloseLocked();

        _document = newDoc;
        _filePath = source;
        _displayName = displayName;
        _memoryHandle = memoryHandle;
        _memoryLength = memoryLength;

        int count = PdfiumNative.FPDF_GetPageCount(_document);
        var metrics = new List<PageMetrics>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            double w = 612;
            double h = 792;
            if (PdfiumNative.FPDF_GetPageSizeByIndex(_document, i, out double pw, out double ph) != 0 && pw > 0 && ph > 0)
            {
                w = pw;
                h = ph;
            }

            string label = ReadPageLabelLocked(_document, i);
            if (string.IsNullOrWhiteSpace(label))
            {
                label = (i + 1).ToString();
            }

            metrics.Add(new PageMetrics(i, w, h, label));
        }

        _pages = metrics;
    }

    public void Close()
    {
        lock (PdfiumLock)
        {
            CloseLocked();
        }
    }

    private void CloseLocked()
    {
        if (_document != IntPtr.Zero)
        {
            PdfiumNative.FPDF_CloseDocument(_document);
            _document = IntPtr.Zero;
        }

        // Only after the document is closed: until then PDFium may still read these bytes.
        if (_memoryHandle.IsAllocated)
        {
            _memoryHandle.Free();
        }

        _memoryHandle = default;
        _memoryLength = 0;
        _filePath = string.Empty;
        _displayName = string.Empty;
        _pages = [];
    }

    /// <summary>
    /// Renders a PDF page into a frozen, cross-thread-safe WPF BitmapSource.
    /// </summary>
    public BitmapSource? RenderPage(
        int pageIndex,
        int targetPixelWidth,
        int targetPixelHeight,
        int rotationQuarterTurns = 0,
        bool nightReadingMode = false,
        bool forPrint = false)
    {
        if (targetPixelWidth <= 0 || targetPixelHeight <= 0)
        {
            return null;
        }

        int width = Math.Clamp(targetPixelWidth, 1, MaxRenderDimension);
        int height = Math.Clamp(targetPixelHeight, 1, MaxRenderDimension);

        long totalPixels = (long)width * height;
        if (totalPixels > MaxRenderPixels)
        {
            double scale = Math.Sqrt((double)MaxRenderPixels / totalPixels);
            width = Math.Max(1, (int)(width * scale));
            height = Math.Max(1, (int)(height * scale));
        }

        int rot = ((rotationQuarterTurns % 4) + 4) % 4;

        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count)
            {
                return null;
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return null;
            }

            IntPtr bitmap = IntPtr.Zero;
            try
            {
                bitmap = PdfiumNative.FPDFBitmap_CreateEx(
                    width,
                    height,
                    PdfiumNative.FPDFBitmap_BGRA,
                    IntPtr.Zero,
                    0);

                if (bitmap == IntPtr.Zero)
                {
                    return null;
                }

                PdfiumNative.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);

                int flags = forPrint
                    ? (PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_PRINTING)
                    : (PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT);

                PdfiumNative.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, rot, flags);

                IntPtr buffer = PdfiumNative.FPDFBitmap_GetBuffer(bitmap);
                int stride = PdfiumNative.FPDFBitmap_GetStride(bitmap);
                if (buffer == IntPtr.Zero || stride <= 0)
                {
                    return null;
                }

                int byteCount = stride * height;
                BitmapSource source;

                if (!nightReadingMode || forPrint)
                {
                    source = BitmapSource.Create(
                        width,
                        height,
                        96.0,
                        96.0,
                        PixelFormats.Bgra32,
                        null,
                        buffer,
                        byteCount,
                        stride);
                }
                else
                {
                    byte[] pixels = new byte[byteCount];
                    Marshal.Copy(buffer, pixels, 0, byteCount);
                    ApplyNightModePalette(pixels, width, height, stride);

                    source = BitmapSource.Create(
                        width,
                        height,
                        96.0,
                        96.0,
                        PixelFormats.Bgra32,
                        null,
                        pixels,
                        stride);
                }

                source.Freeze();
                return source;
            }
            finally
            {
                if (bitmap != IntPtr.Zero)
                {
                    PdfiumNative.FPDFBitmap_Destroy(bitmap);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    private static void ApplyNightModePalette(byte[] pixels, int width, int height, int stride)
    {
        // Map pure white (#FFFFFF) -> comfortable dark charcoal (#1C1E22)
        // and pure black (#000000) -> soft off-white (#E8E8EA) for low-glare reading.
        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * stride;
            int rowEnd = rowOffset + (width * 4);
            for (int i = rowOffset; i < rowEnd; i += 4)
            {
                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];

                pixels[i] = (byte)(34 + ((255 - b) * 200) / 255);
                pixels[i + 1] = (byte)(30 + ((255 - g) * 202) / 255);
                pixels[i + 2] = (byte)(28 + ((255 - r) * 204) / 255);
                pixels[i + 3] = 255;
            }
        }
    }

    public List<PdfBookmarkItem> GetBookmarks()
    {
        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero)
            {
                return [];
            }

            var visited = new HashSet<IntPtr>();
            return ReadBookmarkLevelLocked(_document, IntPtr.Zero, visited, depth: 0);
        }
    }

    private static List<PdfBookmarkItem> ReadBookmarkLevelLocked(
        IntPtr doc,
        IntPtr parentBookmark,
        HashSet<IntPtr> visited,
        int depth)
    {
        const int MaxDepth = 48;
        if (depth >= MaxDepth)
        {
            return [];
        }

        var items = new List<PdfBookmarkItem>();
        IntPtr current = PdfiumNative.FPDFBookmark_GetFirstChild(doc, parentBookmark);

        while (current != IntPtr.Zero && visited.Add(current))
        {
            string title = ReadBookmarkTitleLocked(current);
            int? targetPage = null;
            string? externalUri = null;

            IntPtr dest = PdfiumNative.FPDFBookmark_GetDest(doc, current);
            if (dest != IntPtr.Zero)
            {
                int idx = PdfiumNative.FPDFDest_GetDestPageIndex(doc, dest);
                if (idx >= 0)
                {
                    targetPage = idx;
                }
            }
            else
            {
                IntPtr action = PdfiumNative.FPDFBookmark_GetAction(current);
                if (action != IntPtr.Zero)
                {
                    uint actionType = PdfiumNative.FPDFAction_GetType(action);
                    if (actionType == PdfiumNative.PDFACTION_GOTO)
                    {
                        IntPtr actionDest = PdfiumNative.FPDFAction_GetDest(doc, action);
                        if (actionDest != IntPtr.Zero)
                        {
                            int idx = PdfiumNative.FPDFDest_GetDestPageIndex(doc, actionDest);
                            if (idx >= 0)
                            {
                                targetPage = idx;
                            }
                        }
                    }
                    else if (actionType == PdfiumNative.PDFACTION_URI)
                    {
                        externalUri = ReadActionUriLocked(doc, action);
                    }
                }
            }

            var item = new PdfBookmarkItem
            {
                Title = string.IsNullOrWhiteSpace(title) ? "(Untitled)" : title,
                TargetPageIndex = targetPage,
                ExternalUri = externalUri
            };

            item.Children.AddRange(ReadBookmarkLevelLocked(doc, current, visited, depth + 1));
            items.Add(item);

            current = PdfiumNative.FPDFBookmark_GetNextSibling(doc, current);
        }

        return items;
    }

    public string GetPageText(int pageIndex)
    {
        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count)
            {
                return string.Empty;
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return string.Empty;
            }

            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero)
                {
                    return string.Empty;
                }

                int charCount = PdfiumNative.FPDFText_CountChars(textPage);
                if (charCount <= 0)
                {
                    return string.Empty;
                }

                return ExtractTextLocked(textPage, 0, charCount);
            }
            finally
            {
                if (textPage != IntPtr.Zero)
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public int GetCharIndexAtPoint(
        int pageIndex,
        double dipX,
        double dipY,
        double displayWidth,
        double displayHeight,
        int rotationQuarterTurns)
    {
        if (displayWidth <= 0 || displayHeight <= 0)
        {
            return -1;
        }

        int rot = ((rotationQuarterTurns % 4) + 4) % 4;
        int scaledW = Math.Max(1, (int)Math.Round(displayWidth * 10));
        int scaledH = Math.Max(1, (int)Math.Round(displayHeight * 10));
        int devX = (int)Math.Round(dipX * 10);
        int devY = (int)Math.Round(dipY * 10);

        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count)
            {
                return -1;
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return -1;
            }

            IntPtr textPage = IntPtr.Zero;
            try
            {
                if (PdfiumNative.FPDF_DeviceToPage(page, 0, 0, scaledW, scaledH, rot, devX, devY, out double px, out double py) == 0)
                {
                    return -1;
                }

                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero)
                {
                    return -1;
                }

                int idx = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, px, py, 14.0, 14.0);
                return idx >= 0 ? idx : -1;
            }
            finally
            {
                if (textPage != IntPtr.Zero)
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public (int Start, int End)? GetWordRangeAtChar(int pageIndex, int charIndex)
    {
        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count || charIndex < 0)
            {
                return null;
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return null;
            }

            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero)
                {
                    return null;
                }

                int total = PdfiumNative.FPDFText_CountChars(textPage);
                if (charIndex >= total)
                {
                    return null;
                }

                static bool IsWordChar(uint ch) =>
                    ch <= 0xFFFF && (char.IsLetterOrDigit((char)ch) || ch == '_' || ch == '-');

                uint center = PdfiumNative.FPDFText_GetUnicode(textPage, charIndex);
                if (!IsWordChar(center))
                {
                    return (charIndex, charIndex);
                }

                int start = charIndex;
                while (start > 0 && IsWordChar(PdfiumNative.FPDFText_GetUnicode(textPage, start - 1)))
                {
                    start--;
                }

                int end = charIndex;
                while (end + 1 < total && IsWordChar(PdfiumNative.FPDFText_GetUnicode(textPage, end + 1)))
                {
                    end++;
                }

                return (start, end);
            }
            finally
            {
                if (textPage != IntPtr.Zero)
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public (int Start, int End)? GetLineRangeAtChar(int pageIndex, int charIndex)
    {
        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count || charIndex < 0)
            {
                return null;
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return null;
            }

            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero)
                {
                    return null;
                }

                int total = PdfiumNative.FPDFText_CountChars(textPage);
                if (charIndex >= total)
                {
                    return null;
                }

                static bool IsLineBreak(uint ch) => ch == '\r' || ch == '\n';

                int start = charIndex;
                while (start > 0 && !IsLineBreak(PdfiumNative.FPDFText_GetUnicode(textPage, start - 1)))
                {
                    start--;
                }

                int end = charIndex;
                while (end + 1 < total && !IsLineBreak(PdfiumNative.FPDFText_GetUnicode(textPage, end + 1)))
                {
                    end++;
                }

                return (start, end);
            }
            finally
            {
                if (textPage != IntPtr.Zero)
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public (IReadOnlyList<NormalizedRect> Rects, string Text) GetSelection(
        int pageIndex,
        int anchorCharIndex,
        int currentCharIndex)
    {
        int start = Math.Min(anchorCharIndex, currentCharIndex);
        int end = Math.Max(anchorCharIndex, currentCharIndex);
        if (start < 0)
        {
            return ([], string.Empty);
        }

        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count)
            {
                return ([], string.Empty);
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return ([], string.Empty);
            }

            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero)
                {
                    return ([], string.Empty);
                }

                int total = PdfiumNative.FPDFText_CountChars(textPage);
                if (total <= 0 || start >= total)
                {
                    return ([], string.Empty);
                }

                int clampedEnd = Math.Min(end, total - 1);
                int count = clampedEnd - start + 1;

                var rects = GetTextRangeRectsLocked(page, textPage, start, count);
                string text = ExtractTextLocked(textPage, start, count);
                return (rects, text);
            }
            finally
            {
                if (textPage != IntPtr.Zero)
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public (IReadOnlyList<NormalizedRect> Rects, string Text) GetSelectAllPage(int pageIndex)
    {
        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count)
            {
                return ([], string.Empty);
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return ([], string.Empty);
            }

            IntPtr textPage = IntPtr.Zero;
            try
            {
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage == IntPtr.Zero)
                {
                    return ([], string.Empty);
                }

                int total = PdfiumNative.FPDFText_CountChars(textPage);
                if (total <= 0)
                {
                    return ([], string.Empty);
                }

                var rects = GetTextRangeRectsLocked(page, textPage, 0, total);
                string text = ExtractTextLocked(textPage, 0, total);
                return (rects, text);
            }
            finally
            {
                if (textPage != IntPtr.Zero)
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public PdfLinkInfo? GetLinkAtPoint(
        int pageIndex,
        double dipX,
        double dipY,
        double displayWidth,
        double displayHeight,
        int rotationQuarterTurns)
    {
        if (displayWidth <= 0 || displayHeight <= 0)
        {
            return null;
        }

        int rot = ((rotationQuarterTurns % 4) + 4) % 4;
        int scaledW = Math.Max(1, (int)Math.Round(displayWidth * 10));
        int scaledH = Math.Max(1, (int)Math.Round(displayHeight * 10));
        int devX = (int)Math.Round(dipX * 10);
        int devY = (int)Math.Round(dipY * 10);

        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pages.Count)
            {
                return null;
            }

            IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
            if (page == IntPtr.Zero)
            {
                return null;
            }

            IntPtr textPage = IntPtr.Zero;
            IntPtr webLinks = IntPtr.Zero;
            try
            {
                if (PdfiumNative.FPDF_DeviceToPage(page, 0, 0, scaledW, scaledH, rot, devX, devY, out double px, out double py) == 0)
                {
                    return null;
                }

                // 1. Check formal PDF link annotations first.
                IntPtr link = PdfiumNative.FPDFLink_GetLinkAtPoint(page, px, py);
                if (link != IntPtr.Zero)
                {
                    IntPtr dest = PdfiumNative.FPDFLink_GetDest(_document, link);
                    if (dest != IntPtr.Zero)
                    {
                        int targetPage = PdfiumNative.FPDFDest_GetDestPageIndex(_document, dest);
                        if (targetPage >= 0)
                        {
                            return new PdfLinkInfo(targetPage, null);
                        }
                    }

                    IntPtr action = PdfiumNative.FPDFLink_GetAction(link);
                    if (action != IntPtr.Zero)
                    {
                        uint actionType = PdfiumNative.FPDFAction_GetType(action);
                        if (actionType == PdfiumNative.PDFACTION_GOTO)
                        {
                            IntPtr actionDest = PdfiumNative.FPDFAction_GetDest(_document, action);
                            if (actionDest != IntPtr.Zero)
                            {
                                int targetPage = PdfiumNative.FPDFDest_GetDestPageIndex(_document, actionDest);
                                if (targetPage >= 0)
                                {
                                    return new PdfLinkInfo(targetPage, null);
                                }
                            }
                        }
                        else if (actionType == PdfiumNative.PDFACTION_URI)
                        {
                            string? uri = ReadActionUriLocked(_document, action);
                            if (!string.IsNullOrWhiteSpace(uri))
                            {
                                return new PdfLinkInfo(null, uri);
                            }
                        }
                    }
                }

                // 2. Fallback: check auto-detected web URLs in page text.
                textPage = PdfiumNative.FPDFText_LoadPage(page);
                if (textPage != IntPtr.Zero)
                {
                    webLinks = PdfiumNative.FPDFLink_LoadWebLinks(textPage);
                    if (webLinks != IntPtr.Zero)
                    {
                        int linkCount = PdfiumNative.FPDFLink_CountWebLinks(webLinks);
                        for (int i = 0; i < linkCount; i++)
                        {
                            int rectCount = PdfiumNative.FPDFLink_CountRects(webLinks, i);
                            for (int r = 0; r < rectCount; r++)
                            {
                                if (PdfiumNative.FPDFLink_GetRect(webLinks, i, r, out double left, out double top, out double right, out double bottom) != 0)
                                {
                                    double minX = Math.Min(left, right);
                                    double maxX = Math.Max(left, right);
                                    double minY = Math.Min(bottom, top);
                                    double maxY = Math.Max(bottom, top);
                                    if (px >= minX && px <= maxX && py >= minY && py <= maxY)
                                    {
                                        string? url = ReadWebLinkUrlLocked(webLinks, i);
                                        if (!string.IsNullOrWhiteSpace(url))
                                        {
                                            return new PdfLinkInfo(null, url);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                return null;
            }
            finally
            {
                if (webLinks != IntPtr.Zero)
                {
                    PdfiumNative.FPDFLink_CloseWebLinks(webLinks);
                }

                if (textPage != IntPtr.Zero)
                {
                    PdfiumNative.FPDFText_ClosePage(textPage);
                }

                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public Task<List<PdfSearchMatch>> SearchAllPagesAsync(
        string query,
        bool caseSensitive,
        bool wholeWord,
        CancellationToken cancellationToken)
    {
        return Task.Run(() => SearchAllPages(query, caseSensitive, wholeWord, cancellationToken), cancellationToken);
    }

    public List<PdfSearchMatch> SearchAllPages(
        string query,
        bool caseSensitive = false,
        bool wholeWord = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query))
        {
            return [];
        }

        uint flags = 0;
        if (caseSensitive)
        {
            flags |= PdfiumNative.FPDF_MATCHCASE;
        }

        if (wholeWord)
        {
            flags |= PdfiumNative.FPDF_MATCHWHOLEWORD;
        }

        int totalPages;
        IntPtr expectedDoc;
        lock (PdfiumLock)
        {
            expectedDoc = _document;
            totalPages = _pages.Count;
        }

        if (expectedDoc == IntPtr.Zero || totalPages == 0)
        {
            return [];
        }

        var results = new List<PdfSearchMatch>();

        for (int pageIndex = 0; pageIndex < totalPages; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (PdfiumLock)
            {
                if (_document != expectedDoc || _document == IntPtr.Zero)
                {
                    return [];
                }

                IntPtr page = PdfiumNative.FPDF_LoadPage(_document, pageIndex);
                if (page == IntPtr.Zero)
                {
                    continue;
                }

                IntPtr textPage = IntPtr.Zero;
                IntPtr searchHandle = IntPtr.Zero;
                try
                {
                    textPage = PdfiumNative.FPDFText_LoadPage(page);
                    if (textPage == IntPtr.Zero)
                    {
                        continue;
                    }

                    int totalChars = PdfiumNative.FPDFText_CountChars(textPage);
                    searchHandle = PdfiumNative.FPDFText_FindStart(textPage, query, flags, 0);
                    if (searchHandle == IntPtr.Zero)
                    {
                        continue;
                    }

                    while (PdfiumNative.FPDFText_FindNext(searchHandle) != 0)
                    {
                        int matchStart = PdfiumNative.FPDFText_GetSchResultIndex(searchHandle);
                        int matchCount = PdfiumNative.FPDFText_GetSchCount(searchHandle);
                        if (matchStart < 0 || matchCount <= 0)
                        {
                            continue;
                        }

                        var rects = GetTextRangeRectsLocked(page, textPage, matchStart, matchCount);
                        int snippetStart = Math.Max(0, matchStart - 24);
                        int snippetEnd = Math.Min(totalChars, matchStart + matchCount + 24);
                        string snippet = ExtractTextLocked(textPage, snippetStart, snippetEnd - snippetStart)
                            .Replace("\r", " ")
                            .Replace("\n", " ")
                            .Trim();

                        results.Add(new PdfSearchMatch(pageIndex, matchStart, matchCount, rects, snippet));
                    }
                }
                finally
                {
                    if (searchHandle != IntPtr.Zero)
                    {
                        PdfiumNative.FPDFText_FindClose(searchHandle);
                    }

                    if (textPage != IntPtr.Zero)
                    {
                        PdfiumNative.FPDFText_ClosePage(textPage);
                    }

                    PdfiumNative.FPDF_ClosePage(page);
                }
            }
        }

        return results;
    }

    public PdfDocumentProperties? GetProperties()
    {
        lock (PdfiumLock)
        {
            if (_document == IntPtr.Zero)
            {
                return null;
            }

            long fileSize = _memoryLength;
            try
            {
                if (!_memoryHandle.IsAllocated && File.Exists(_filePath))
                {
                    fileSize = new FileInfo(_filePath).Length;
                }
            }
            catch
            {
                // Ignore IO error.
            }

            string version = "Unknown";
            if (PdfiumNative.FPDF_GetFileVersion(_document, out int ver) != 0 && ver > 0)
            {
                version = $"{ver / 10}.{ver % 10}";
            }

            double firstW = _pages.Count > 0 ? _pages[0].WidthPoints : 0;
            double firstH = _pages.Count > 0 ? _pages[0].HeightPoints : 0;

            return new PdfDocumentProperties(
                FilePath: _filePath,
                FileName: _displayName,
                FileSizeBytes: fileSize,
                PageCount: _pages.Count,
                PdfVersion: version,
                Title: ReadMetaTextLocked(_document, "Title"),
                Author: ReadMetaTextLocked(_document, "Author"),
                Subject: ReadMetaTextLocked(_document, "Subject"),
                Keywords: ReadMetaTextLocked(_document, "Keywords"),
                Creator: ReadMetaTextLocked(_document, "Creator"),
                Producer: ReadMetaTextLocked(_document, "Producer"),
                CreationDate: FormatPdfDate(ReadMetaTextLocked(_document, "CreationDate")),
                ModifiedDate: FormatPdfDate(ReadMetaTextLocked(_document, "ModDate")),
                FirstPageWidthPoints: firstW,
                FirstPageHeightPoints: firstH);
        }
    }

    private static List<NormalizedRect> GetTextRangeRectsLocked(IntPtr page, IntPtr textPage, int startIndex, int count)
    {
        int rectCount = PdfiumNative.FPDFText_CountRects(textPage, startIndex, count);
        if (rectCount <= 0)
        {
            return [];
        }

        var rects = new List<NormalizedRect>(rectCount);
        for (int i = 0; i < rectCount; i++)
        {
            if (PdfiumNative.FPDFText_GetRect(textPage, i, out double left, out double top, out double right, out double bottom) == 0)
            {
                continue;
            }

            if (PdfiumNative.FPDF_PageToDevice(page, 0, 0, CoordinateScale, CoordinateScale, 0, left, top, out int x1, out int y1) == 0 ||
                PdfiumNative.FPDF_PageToDevice(page, 0, 0, CoordinateScale, CoordinateScale, 0, right, bottom, out int x2, out int y2) == 0)
            {
                continue;
            }

            double minX = Math.Clamp(Math.Min(x1, x2) / (double)CoordinateScale, 0.0, 1.0);
            double maxX = Math.Clamp(Math.Max(x1, x2) / (double)CoordinateScale, 0.0, 1.0);
            double minY = Math.Clamp(Math.Min(y1, y2) / (double)CoordinateScale, 0.0, 1.0);
            double maxY = Math.Clamp(Math.Max(y1, y2) / (double)CoordinateScale, 0.0, 1.0);

            if (maxX > minX && maxY > minY)
            {
                rects.Add(new NormalizedRect(minX, minY, maxX - minX, maxY - minY));
            }
        }

        return rects;
    }

    private static string ExtractTextLocked(IntPtr textPage, int startIndex, int count)
    {
        if (count <= 0)
        {
            return string.Empty;
        }

        var buffer = new ushort[count + 1];
        int written = PdfiumNative.FPDFText_GetText(textPage, startIndex, count, buffer);
        if (written <= 1)
        {
            return string.Empty;
        }

        int len = Math.Min(written - 1, buffer.Length);
        var chars = new char[len];
        for (int i = 0; i < len; i++)
        {
            chars[i] = (char)buffer[i];
        }

        return new string(chars);
    }

    private static string ReadMetaTextLocked(IntPtr doc, string tag)
    {
        uint bytesNeeded = PdfiumNative.FPDF_GetMetaText(doc, tag, null, 0);
        if (bytesNeeded <= 2)
        {
            return string.Empty;
        }

        byte[] buffer = new byte[bytesNeeded];
        PdfiumNative.FPDF_GetMetaText(doc, tag, buffer, bytesNeeded);
        return Encoding.Unicode.GetString(buffer, 0, (int)bytesNeeded - 2).TrimEnd('\0');
    }

    private static string ReadPageLabelLocked(IntPtr doc, int pageIndex)
    {
        uint bytesNeeded = PdfiumNative.FPDF_GetPageLabel(doc, pageIndex, null, 0);
        if (bytesNeeded <= 2)
        {
            return string.Empty;
        }

        byte[] buffer = new byte[bytesNeeded];
        PdfiumNative.FPDF_GetPageLabel(doc, pageIndex, buffer, bytesNeeded);
        return Encoding.Unicode.GetString(buffer, 0, (int)bytesNeeded - 2).TrimEnd('\0');
    }

    private static string ReadBookmarkTitleLocked(IntPtr bookmark)
    {
        uint bytesNeeded = PdfiumNative.FPDFBookmark_GetTitle(bookmark, null, 0);
        if (bytesNeeded <= 2)
        {
            return string.Empty;
        }

        byte[] buffer = new byte[bytesNeeded];
        PdfiumNative.FPDFBookmark_GetTitle(bookmark, buffer, bytesNeeded);
        return Encoding.Unicode.GetString(buffer, 0, (int)bytesNeeded - 2).TrimEnd('\0');
    }

    private static string? ReadActionUriLocked(IntPtr doc, IntPtr action)
    {
        uint bytesNeeded = PdfiumNative.FPDFAction_GetURIPath(doc, action, null, 0);
        if (bytesNeeded <= 1)
        {
            return null;
        }

        byte[] buffer = new byte[bytesNeeded];
        PdfiumNative.FPDFAction_GetURIPath(doc, action, buffer, bytesNeeded);
        return Encoding.UTF8.GetString(buffer, 0, (int)bytesNeeded - 1).TrimEnd('\0');
    }

    private static string? ReadWebLinkUrlLocked(IntPtr webLinks, int linkIndex)
    {
        int codeUnits = PdfiumNative.FPDFLink_GetURL(webLinks, linkIndex, null, 0);
        if (codeUnits <= 1)
        {
            return null;
        }

        var buffer = new ushort[codeUnits];
        int copied = PdfiumNative.FPDFLink_GetURL(webLinks, linkIndex, buffer, codeUnits);
        if (copied <= 1)
        {
            return null;
        }

        int len = Math.Min(copied - 1, buffer.Length);
        var chars = new char[len];
        for (int i = 0; i < len; i++)
        {
            chars[i] = (char)buffer[i];
        }

        return new string(chars).TrimEnd('\0');
    }

    public static string FormatPdfDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string s = raw.Trim();
        if (s.StartsWith("D:", StringComparison.OrdinalIgnoreCase))
        {
            s = s[2..];
        }

        if (s.Length >= 8 &&
            int.TryParse(s[..4], out int year) &&
            int.TryParse(s[4..6], out int month) &&
            int.TryParse(s[6..8], out int day) &&
            month is >= 1 and <= 12 &&
            day is >= 1 and <= 31)
        {
            int hour = 0, min = 0, sec = 0;
            if (s.Length >= 10) int.TryParse(s[8..10], out hour);
            if (s.Length >= 12) int.TryParse(s[10..12], out min);
            if (s.Length >= 14) int.TryParse(s[12..14], out sec);

            try
            {
                var dt = new DateTime(year, month, day,
                    Math.Clamp(hour, 0, 23),
                    Math.Clamp(min, 0, 59),
                    Math.Clamp(sec, 0, 59));
                return dt.ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch
            {
                return raw;
            }
        }

        return raw;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Close();
        _disposed = true;
    }
}
