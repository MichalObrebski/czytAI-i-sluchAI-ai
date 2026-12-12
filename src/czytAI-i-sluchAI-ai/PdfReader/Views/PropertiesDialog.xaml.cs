using System.Windows;
using czytAI_i_sluchAI_ai.PdfReader.Models;

namespace czytAI_i_sluchAI_ai.PdfReader.Views;

public partial class PropertiesDialog : Window
{
    private sealed record PropertyRow(string Label, string Value);

    public PropertiesDialog(PdfDocumentProperties props)
    {
        InitializeComponent();

        double widthMm = props.FirstPageWidthPoints * 25.4 / 72.0;
        double heightMm = props.FirstPageHeightPoints * 25.4 / 72.0;
        double widthIn = props.FirstPageWidthPoints / 72.0;
        double heightIn = props.FirstPageHeightPoints / 72.0;

        string dimensions = props.FirstPageWidthPoints > 0
            ? $"{widthMm:0.#} × {heightMm:0.#} mm ({widthIn:0.##} × {heightIn:0.##} in)"
            : "—";

        var rows = new List<PropertyRow>
        {
            new("File Name", props.FileName),
            new("Location", props.FilePath),
            new("File Size", FormatSize(props.FileSizeBytes)),
            new("Pages", props.PageCount.ToString()),
            new("Page Size", dimensions),
            new("PDF Version", props.PdfVersion),
            new("Title", OrDash(props.Title)),
            new("Author", OrDash(props.Author)),
            new("Subject", OrDash(props.Subject)),
            new("Keywords", OrDash(props.Keywords)),
            new("Creator", OrDash(props.Creator)),
            new("Producer", OrDash(props.Producer)),
            new("Created", OrDash(props.CreationDate)),
            new("Modified", OrDash(props.ModifiedDate))
        };

        SourceInitialized += (_, _) => Native.WindowTitleBarHelper.ApplyDarkTitleBar(this, czytAI_i_sluchAI_ai.App.IsDarkTheme);
        RowsList.ItemsSource = rows;
    }

    private static string OrDash(string value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.##} MB";
        return $"{mb / 1024.0:0.##} GB";
    }
}
