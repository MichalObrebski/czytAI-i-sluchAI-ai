using System.IO;
using System.Reflection;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Prompts;

/// <summary>
/// System prompt from SystemPrompt.md, followed by the list of recently played tracks so the
/// model does not repeat them.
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

    public SystemPromptProvider(RecentTrackHistory history)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded prompt '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        _basePrompt = reader.ReadToEnd();
    }

    public string GetSystemPrompt() =>
        _history.FormatPromptContext() is { } recentTracks
            ? $"{_basePrompt}\n\n{recentTracks}"
            : _basePrompt;
}
