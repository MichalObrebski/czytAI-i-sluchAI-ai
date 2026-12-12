using System.Text.Json;
using czytAI_i_sluchAI_ai.PdfReader.Services;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Reads extracted text from the currently open PDF document across the current page and
/// lookahead window (or an explicit 1-based page range).
/// </summary>
public sealed class ReadPdfPagesTool : IAgentTool
{
    private readonly PdfReadingContext _context;

    public ReadPdfPagesTool(PdfReadingContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public string Name => "read_pdf_pages";

    public string Description =>
        "Reads text from the currently open PDF document in the built-in reader. Defaults to the current page and upcoming lookahead window pages; optionally accepts 1-based start_page and page_count.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            start_page = new
            {
                type = "integer",
                description = "Optional 1-based starting page number. Omit to read from the user's current page."
            },
            page_count = new
            {
                type = "integer",
                description = "Optional number of pages to read (1 to 10). Omit to use the configured lookahead window size."
            }
        },
        required = Array.Empty<string>()
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        int? startPageOneBased = arguments.GetInt("start_page");
        int? pageCount = arguments.GetInt("page_count");

        return Task.Run(() => ReadPages(startPageOneBased, pageCount), cancellationToken);
    }

    private string ReadPages(int? startPageOneBased, int? pageCount)
    {
        if (!_context.IsDocumentOpen || _context.PageCount <= 0)
        {
            return "No PDF document is currently open in the reader. Ask the user to open a PDF first.";
        }

        int startIndex = startPageOneBased.HasValue
            ? Math.Clamp(startPageOneBased.Value - 1, 0, _context.PageCount - 1)
            : _context.CurrentPageIndex;

        var indices = _context.GetLookaheadPageIndices(startIndex, pageCount);
        if (indices.Count == 0)
        {
            return "No pages available in the requested range.";
        }

        string text = _context.ExtractPagesText(indices, out bool hasReadableText);
        if (!hasReadableText)
        {
            return $"{text}\n\nNo selectable text was found in this page window (the PDF may be scanned images without embedded text).";
        }

        return text;
    }
}
