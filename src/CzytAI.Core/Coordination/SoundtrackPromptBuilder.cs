using System.Text;

using CzytAI.Contracts.Environment;

namespace CzytAI.Core.Coordination;

/// <summary>
/// Builds the agent prompts for automatic soundtrack scoring from an <see cref="EnvironmentUpdate"/>.
/// </summary>
public static class SoundtrackPromptBuilder {
    /// <summary>Prompt for a fresh start: new work, jump to another section, or manual re-score.</summary>
    public static string BuildFreshStartPrompt(EnvironmentUpdate update) {
        ArgumentNullException.ThrowIfNull(update);

        string targetCountGuidance = update.WindowSize switch {
            <= 1 => "1 fitting track",
            2 => "2 complementary tracks forming a smooth arc",
            _ => "2 to 3 complementary tracks forming a cohesive soundtrack arc"
        };

        var sb = new StringBuilder();
        sb.AppendLine($"Trigger: {update.FreshStartReason}. Current location: {update.CurrentLocationLabel}. Lookahead window: {update.WindowLabel} ({update.WindowSize} segment(s)).");
        sb.AppendLine($"The full content for {update.WindowLabel} is included below — do NOT call any environment reading tool.");
        sb.AppendLine($"Build a fresh soundtrack of {targetCountGuidance}:");
        sb.AppendLine("1. Optionally call `search_local_catalog` (with `limit: 10`, omitting `keywords` unless a specific world/culture/theme applies) to discover grounded candidates.");
        sb.AppendLine("2. Call `start_soundtrack_queue` ONCE with the ordered `tracks` array (each with `segment_label` and a crisp, atmospheric 6–12 word `reason` in the excerpt's language) so track 1 plays immediately and the remaining tracks replace the previous playback context cleanly.");
        sb.AppendLine("3. Write your reply in the same language as the excerpt below, formatted as: 1 vivid italicized scene-mood sentence (`*...*`), followed by `- **Track** — Artist *(segment)*: 1-sentence reason` bullets.");
        sb.AppendLine();
        sb.AppendLine(update.ContentText);
        return sb.ToString();
    }

    /// <summary>Prompt for an incremental update that brought new content into the lookahead window.</summary>
    public static string BuildIncrementalPrompt(EnvironmentUpdate update) {
        ArgumentNullException.ThrowIfNull(update);

        string newSegment = string.IsNullOrWhiteSpace(update.NewSegmentLabel)
            ? update.WindowLabel
            : update.NewSegmentLabel;

        var sb = new StringBuilder();
        sb.AppendLine($"Context update: current location is {update.CurrentLocationLabel}; lookahead window covers {update.WindowLabel}; newly entered segment(s): {newSegment}.");
        sb.AppendLine("The full content for the current and newly entered segment(s) is included below — do NOT call any environment reading tool.");
        sb.AppendLine("Inspect `CURRENT READING QUEUE` in your system context first.");
        sb.AppendLine("NEVER call `play_track` or `start_soundtrack_queue` (do not interrupt the track currently playing).");
        sb.AppendLine("If the newly entered segment(s) introduce a noticeable mood/scene/pacing shift OR advance beyond the segments covered by the queue, append 1 fitting track with `queue_track` (with `segment_label` and a crisp 6–12 word `reason` in the excerpt's language) and reply in the excerpt's language with `*1-line mood*` + `- **Track** — Artist *(segment)*: 1-sentence reason`.");
        sb.AppendLine("If the existing queue already fits well or the new content is mostly boilerplate/toc/references, do not queue a song and reply in the excerpt's language with 1 concise sentence explaining why the current queue still fits.");
        sb.AppendLine();
        sb.AppendLine(update.ContentText);
        return sb.ToString();
    }
}
