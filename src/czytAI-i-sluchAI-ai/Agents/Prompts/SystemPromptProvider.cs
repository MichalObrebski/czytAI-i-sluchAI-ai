using System.IO;
using System.Reflection;
using System.Text;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Prompts;

/// <summary>
/// System prompt from SystemPrompt.md, followed by the current session queue and recently
/// played tracks so the model maintains soundtrack continuity without repeating songs.
/// </summary>
/// <remarks>
/// SystemPrompt.md is embedded in the executable (see the .csproj), so it always ships with
/// the app. Editing it therefore requires a rebuild.
/// </remarks>
public sealed class SystemPromptProvider : ISystemPromptProvider
{
    // The resource name is set to the bare file name by LogicalName in the .csproj.
    private const string ResourceName = "SystemPrompt.md";

    private readonly string _basePrompt;
    private readonly RecentTrackHistory _history;
    private readonly SoundtrackQueue _queue;
    private readonly UserTasteProfileService _tasteProfile;
    private readonly AiMusicCatalogService? _aiCatalog;

    public SystemPromptProvider(
        RecentTrackHistory history,
        SoundtrackQueue queue,
        UserTasteProfileService tasteProfile,
        AiMusicCatalogService? aiCatalog = null)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
        _aiCatalog = aiCatalog;

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded prompt '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        _basePrompt = reader.ReadToEnd();
    }

    public string GetSystemPrompt()
    {
        var sb = new StringBuilder(_basePrompt);

        if (_tasteProfile.FormatInstrumentalConstraint() is { } instrumentalConstraint)
        {
            sb.AppendLine().AppendLine().Append(instrumentalConstraint);
        }

        if (_aiCatalog?.FormatPromptConstraint(_tasteProfile.InstrumentalOnly) is { } aiConstraint)
        {
            sb.AppendLine().AppendLine().Append(aiConstraint);
        }

        if (_tasteProfile.FormatPromptContext() is { } tasteContext)
        {
            sb.AppendLine().AppendLine().Append(tasteContext);
        }

        if (_queue.FormatPromptContext() is { } queueContext)
        {
            sb.AppendLine().AppendLine().Append(queueContext);
        }

        if (_history.FormatPromptContext() is { } recentTracks)
        {
            sb.AppendLine().AppendLine().Append(recentTracks);
        }

        return sb.ToString();
    }
}
