using System.Windows;

namespace czytAI_i_sluchAI_ai.PdfReader.Models;

public enum PdfOpenStatus
{
    Success,
    PasswordRequired,
    InvalidFormat,
    FileNotFound,
    UnsupportedSecurity,
    UnknownError
}

public sealed record PdfOpenResult(PdfOpenStatus Status, string? ErrorMessage = null)
{
    public bool IsSuccess => Status == PdfOpenStatus.Success;
}

public sealed record PageMetrics(
    int PageIndex,
    double WidthPoints,
    double HeightPoints,
    string Label)
{
    public double GetDisplayWidth(double zoom, int rotationQuarterTurns)
    {
        bool swapped = (rotationQuarterTurns & 1) == 1;
        double pts = swapped ? HeightPoints : WidthPoints;
        return pts * (96.0 / 72.0) * zoom;
    }

    public double GetDisplayHeight(double zoom, int rotationQuarterTurns)
    {
        bool swapped = (rotationQuarterTurns & 1) == 1;
        double pts = swapped ? WidthPoints : HeightPoints;
        return pts * (96.0 / 72.0) * zoom;
    }
}

/// <summary>
/// Normalized [0..1] rectangle in top-left display space for an unrotated (user rotation = 0) page.
/// </summary>
public readonly record struct NormalizedRect(double X, double Y, double Width, double Height)
{
    public Rect ToDisplayRect(double displayWidth, double displayHeight, int rotationQuarterTurns)
    {
        int rot = ((rotationQuarterTurns % 4) + 4) % 4;
        (double nx, double ny, double nw, double nh) = rot switch
        {
            1 => (1.0 - Y - Height, X, Height, Width),
            2 => (1.0 - X - Width, 1.0 - Y - Height, Width, Height),
            3 => (Y, 1.0 - X - Width, Height, Width),
            _ => (X, Y, Width, Height)
        };

        return new Rect(
            Math.Max(0, nx * displayWidth),
            Math.Max(0, ny * displayHeight),
            Math.Max(1, nw * displayWidth),
            Math.Max(1, nh * displayHeight));
    }
}

public sealed class PdfBookmarkItem
{
    public string Title { get; init; } = string.Empty;
    public int? TargetPageIndex { get; init; }
    public string? ExternalUri { get; init; }
    public List<PdfBookmarkItem> Children { get; } = [];
    public string PageBadge => TargetPageIndex.HasValue ? (TargetPageIndex.Value + 1).ToString() : string.Empty;
}

public sealed record PdfSearchMatch(
    int PageIndex,
    int CharIndex,
    int CharCount,
    IReadOnlyList<NormalizedRect> Rects,
    string Snippet);

public sealed record PdfLinkInfo(
    int? TargetPageIndex,
    string? Uri)
{
    public bool IsInternal => TargetPageIndex.HasValue;
    public bool IsExternal => !string.IsNullOrWhiteSpace(Uri);

    public string TooltipText =>
        IsInternal ? $"Go to page {TargetPageIndex!.Value + 1}" :
        IsExternal ? Uri! : string.Empty;
}

public sealed record PdfDocumentProperties(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    int PageCount,
    string PdfVersion,
    string Title,
    string Author,
    string Subject,
    string Keywords,
    string Creator,
    string Producer,
    string CreationDate,
    string ModifiedDate,
    double FirstPageWidthPoints,
    double FirstPageHeightPoints);
