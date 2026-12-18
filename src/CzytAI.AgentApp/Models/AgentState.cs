namespace CzytAI.AgentApp.Models;

/// <summary>
/// Persisted UI and music/AI personalization preferences for the standalone Agent Companion app.
/// Stored in <c>%LocalAppData%\czytAI-i-sluchAI-ai\agent_state.json</c>.
/// </summary>
public sealed class AgentState {
    public bool IsDarkTheme { get; set; }
    public bool IsAutoSyncEnabled { get; set; } = true;
    public string? PersonalizationStrength { get; set; }
    public bool? IsInstrumentalOnly { get; set; }
    public bool? IsAiModeEnabled { get; set; }
    public string? AiMusicStyle { get; set; }
    public string? AiPlaylistUrls { get; set; }
    public bool IsQueueExpanded { get; set; } = true;
    public bool IsAlwaysOnTop { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 420;
    public double WindowHeight { get; set; } = 780;
    public bool IsMaximized { get; set; }
}
