using System.Text;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

/// <summary>
/// Builds the agent prompts for automatic soundtrack scoring of the PDF lookahead window,
/// and formats page ranges for prompts, status lines and logs.
/// </summary>
internal static class SoundtrackPromptBuilder
{
    /// <summary>Prompt for a fresh start: new PDF, jump to another section, or manual re-score.</summary>
    public static string BuildFreshStartPrompt(
        string triggerReason,
        int currentPageIndex,
        IReadOnlyList<int> windowIndices,
        string extractedText)
    {
        string targetCountGuidance = windowIndices.Count switch
        {
            <= 1 => "1 fitting track",
            2 => "2 complementary tracks forming a smooth arc",
            _ => "2 to 3 complementary tracks forming a cohesive soundtrack arc"
        };

        var sb = new StringBuilder();
        sb.AppendLine($"Trigger: {triggerReason}. Current page: {currentPageIndex + 1}. Lookahead window: {FormatPageRange(windowIndices)} ({windowIndices.Count} page(s)).");
        sb.AppendLine($"The full text for {FormatPageRange(windowIndices)} is included below — do NOT call `read_pdf_pages`.");
        sb.AppendLine($"Build a fresh soundtrack of {targetCountGuidance}:");
        sb.AppendLine("1. Optionally call `search_local_catalog` (with `limit: 10`, omitting `keywords` unless a specific world/culture/theme applies) to discover grounded candidates.");
        sb.AppendLine("2. Call `start_soundtrack_queue` ONCE with the ordered `tracks` array (each with `page_range` and a crisp, atmospheric 6–12 word `reason` in the PDF's language) so track 1 plays immediately and the remaining tracks replace the previous Spotify context cleanly.");
        sb.AppendLine("3. Write your reply in the same language as the PDF excerpt below, formatted as: 1 vivid italicized scene-mood sentence (`*...*`), followed by `- **Track** — Artist *(page)*: 1-sentence reason` bullets.");
        sb.AppendLine();
        sb.AppendLine(extractedText);
        return sb.ToString();
    }

    /// <summary>Prompt for a page turn that brought new pages into the lookahead window.</summary>
    public static string BuildIncrementalPrompt(
        int currentPageIndex,
        IReadOnlyList<int> windowIndices,
        IReadOnlyList<int> newPages,
        string extractedText)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Page turn update: reader is now on page {currentPageIndex + 1}; lookahead window covers {FormatPageRange(windowIndices)}; newly entered page(s): {FormatPageRange(newPages)}.");
        sb.AppendLine("The full text for the current page and the `(NEW)` page(s) is included below — do NOT call `read_pdf_pages`.");
        sb.AppendLine("Inspect `CURRENT READING QUEUE` in your system context first.");
        sb.AppendLine("NEVER call `play_spotify_song` or `start_soundtrack_queue` (do not interrupt the track currently playing).");
        sb.AppendLine("If the `(NEW)` page(s) introduce a noticeable mood/scene/pacing shift OR advance beyond the pages covered by the queue, append 1 fitting track with `queue_spotify_song` (with `page_range` and a crisp 6–12 word `reason` in the PDF's language) and reply in the PDF's language with `*1-line mood*` + `- **Track** — Artist *(page)*: 1-sentence reason`.");
        sb.AppendLine("If the existing queue already fits the `(NEW)` page(s) well or the new page is mostly boilerplate/toc/references, do not queue a song and reply in the PDF's language with 1 concise sentence explaining why the current queue still fits.");
        sb.AppendLine();
        sb.AppendLine(extractedText);
        return sb.ToString();
    }

    /// <summary>
    /// True when text extracted by <see cref="PdfReadingContext.ExtractPagesText"/> has
    /// selectable text under at least one of the <paramref name="newPages"/> marked as new.
    /// </summary>
    public static bool HasNewPagesBody(string extracted, IReadOnlyList<int> newPages)
    {
        var newHeaders = newPages.Select(p => $"--- Page {p + 1} (NEW) ---").ToHashSet(StringComparer.Ordinal);
        bool inNewSection = false;

        foreach (string rawLine in extracted.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("--- Page ", StringComparison.Ordinal))
            {
                inNewSection = newHeaders.Contains(line);
                continue;
            }

            if (inNewSection && line.Length > 0 && line != "[No selectable text on this page]")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Formats zero-based page indices as a 1-based range, such as "p. 3" or "p. 3-5".</summary>
    public static string FormatPageRange(IReadOnlyList<int> zeroBasedPages)
    {
        if (zeroBasedPages.Count == 0)
        {
            return "none";
        }

        if (zeroBasedPages.Count == 1)
        {
            return $"p. {zeroBasedPages[0] + 1}";
        }

        int first = zeroBasedPages[0] + 1;
        int last = zeroBasedPages[^1] + 1;
        return $"p. {first}-{last}";
    }
}
