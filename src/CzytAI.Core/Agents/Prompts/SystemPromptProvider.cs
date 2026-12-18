using System.IO;
using System.Reflection;
using System.Text;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Music;
using CzytAI.Core.Music;

namespace CzytAI.Core.Agents.Prompts;

/// <summary>
/// System prompt from SystemPrompt.md, followed by environment instructions, music provider
/// guidance, constraints, taste profile, current session queue, and recently played tracks.
/// </summary>
public sealed class SystemPromptProvider : ISystemPromptProvider {
    private const string ResourceName = "SystemPrompt.md";

    private readonly string _basePrompt;
    private readonly RecentTrackHistory _history;
    private readonly SoundtrackQueue _queue;
    private readonly UserTasteProfileService _tasteProfile;
    private readonly AiMusicCatalogService? _aiCatalog;
    private readonly ISoundtrackEnvironment? _environment;
    private readonly IMusicProvider? _musicProvider;

    public SystemPromptProvider(
        RecentTrackHistory history,
        SoundtrackQueue queue,
        UserTasteProfileService tasteProfile,
        AiMusicCatalogService? aiCatalog = null,
        ISoundtrackEnvironment? environment = null,
        IMusicProvider? musicProvider = null) {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _tasteProfile = tasteProfile ?? throw new ArgumentNullException(nameof(tasteProfile));
        _aiCatalog = aiCatalog;
        _environment = environment;
        _musicProvider = musicProvider;

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded prompt '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        _basePrompt = reader.ReadToEnd();
    }

    public string GetSystemPrompt() {
        var sb = new StringBuilder(_basePrompt);

        if (FormatEnvironmentAddendum() is { } envAddendum) {
            sb.AppendLine().AppendLine().Append(envAddendum);
        }

        if (FormatMusicProviderAddendum() is { } providerAddendum) {
            sb.AppendLine().AppendLine().Append(providerAddendum);
        }

        if (_tasteProfile.FormatInstrumentalConstraint() is { } instrumentalConstraint) {
            sb.AppendLine().AppendLine().Append(instrumentalConstraint);
        }

        if (_aiCatalog?.FormatPromptConstraint(_tasteProfile.InstrumentalOnly) is { } aiConstraint) {
            sb.AppendLine().AppendLine().Append(aiConstraint);
        }

        if (_tasteProfile.FormatPromptContext() is { } tasteContext) {
            sb.AppendLine().AppendLine().Append(tasteContext);
        }

        if (_queue.FormatPromptContext() is { } queueContext) {
            sb.AppendLine().AppendLine().Append(queueContext);
        }

        if (_history.FormatPromptContext() is { } recentTracks) {
            sb.AppendLine().AppendLine().Append(recentTracks);
        }

        return sb.ToString();
    }

    private string? FormatEnvironmentAddendum() {
        if (_environment is null) {
            return null;
        }

        var parts = new List<string>();
        if (_environment.IsConnected) {
            string label = _environment.DisplayName ?? _environment.EnvironmentId ?? "Connected Environment";
            parts.Add($"ACTIVE ENVIRONMENT ({label}):");

            if (!string.IsNullOrWhiteSpace(_environment.PromptInstructions)) {
                parts.Add(_environment.PromptInstructions.Trim());
            }

            if (!_environment.HasActiveContext && !string.IsNullOrWhiteSpace(_environment.PromptEmptyHint)) {
                parts.Add(_environment.PromptEmptyHint.Trim());
            }
        }
        else {
            string hint = !string.IsNullOrWhiteSpace(_environment.PromptEmptyHint)
                ? _environment.PromptEmptyHint.Trim()
                : "No external reading or viewing environment is currently connected. Focus on general conversation or direct music requests.";
            parts.Add($"ACTIVE ENVIRONMENT (Disconnected): {hint}");
        }

        return parts.Count > 0 ? string.Join(Environment.NewLine, parts) : null;
    }

    private string? FormatMusicProviderAddendum() {
        if (_musicProvider is null || string.IsNullOrWhiteSpace(_musicProvider.PromptAddendum)) {
            return null;
        }

        return $"MUSIC PROVIDER ({_musicProvider.DisplayName}):{Environment.NewLine}{_musicProvider.PromptAddendum.Trim()}";
    }
}
