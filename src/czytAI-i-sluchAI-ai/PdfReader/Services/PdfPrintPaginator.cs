using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using czytAI_i_sluchAI_ai.PdfReader.Models;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

/// <summary>
/// Prints PDF pages cleanly through WPF's PrintDialog by rendering each page at 300 DPI via PDFium.
/// </summary>
public sealed class PdfPrintPaginator : DocumentPaginator
{
    private const double PrintDpi = 300.0;

    private readonly PdfDocumentService _documentService;
    private readonly int _startPageIndex;
    private readonly int _pageCount;
    private readonly int _rotationQuarterTurns;
    private Size _pageSize;

    public PdfPrintPaginator(
        PdfDocumentService documentService,
        Size printableAreaSize,
        int startPageIndex,
        int endPageIndexInclusive,
        int rotationQuarterTurns)
    {
        _documentService = documentService;
        _pageSize = printableAreaSize;
        _startPageIndex = Math.Clamp(startPageIndex, 0, Math.Max(0, documentService.PageCount - 1));
        int clampedEnd = Math.Clamp(endPageIndexInclusive, _startPageIndex, Math.Max(0, documentService.PageCount - 1));
        _pageCount = documentService.PageCount == 0 ? 0 : (clampedEnd - _startPageIndex + 1);
        _rotationQuarterTurns = rotationQuarterTurns;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _pageCount;

    public override Size PageSize
    {
        get => _pageSize;
        set => _pageSize = value;
    }

    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        int pdfPageIndex = _startPageIndex + pageNumber;
        if (pdfPageIndex < 0 || pdfPageIndex >= _documentService.PageCount)
        {
            return DocumentPage.Missing;
        }

        PageMetrics metrics = _documentService.Pages[pdfPageIndex];
        bool swapped = (_rotationQuarterTurns & 1) == 1;
        double pdfWidthInches = (swapped ? metrics.HeightPoints : metrics.WidthPoints) / 72.0;
        double pdfHeightInches = (swapped ? metrics.WidthPoints : metrics.HeightPoints) / 72.0;

        int renderWidth = Math.Max(1, (int)Math.Round(pdfWidthInches * PrintDpi));
        int renderHeight = Math.Max(1, (int)Math.Round(pdfHeightInches * PrintDpi));

        BitmapSource? bitmap = _documentService.RenderPage(
            pdfPageIndex,
            renderWidth,
            renderHeight,
            _rotationQuarterTurns,
            nightReadingMode: false,
            forPrint: true);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, _pageSize.Width, _pageSize.Height));

            if (bitmap is not null)
            {
                double scaleX = _pageSize.Width / (pdfWidthInches * 96.0);
                double scaleY = _pageSize.Height / (pdfHeightInches * 96.0);
                double fitScale = Math.Min(scaleX, scaleY);

                double drawW = pdfWidthInches * 96.0 * fitScale;
                double drawH = pdfHeightInches * 96.0 * fitScale;
                double offsetX = (_pageSize.Width - drawW) / 2.0;
                double offsetY = (_pageSize.Height - drawH) / 2.0;

                dc.DrawImage(bitmap, new Rect(offsetX, offsetY, drawW, drawH));
            }
        }

        return new DocumentPage(visual, _pageSize, new Rect(_pageSize), new Rect(_pageSize));
    }
}
