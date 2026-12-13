namespace czytAI_i_sluchAI_ai.PdfReader.Models;

public sealed class RecentFileEntry
{
    public string FilePath { get; set; } = string.Empty;
    public int LastPageIndex { get; set; }
    public double LastZoom { get; set; } = 1.0;
    public DateTime LastOpenedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AppState
{
    public bool IsDarkTheme { get; set; }
    public bool IsNightReadingMode { get; set; }
    public bool IsSidebarOpen { get; set; } = true;
    public bool IsAgentPanelOpen { get; set; } = true;
    public bool IsAutoSyncEnabled { get; set; } = true;
    public string? PersonalizationStrength { get; set; }
    public bool? IsInstrumentalOnly { get; set; }
    public bool? IsAiModeEnabled { get; set; }
    public string? AiMusicStyle { get; set; }
    public string? AiPlaylistUrls { get; set; }
    public bool IsQueueExpanded { get; set; } = true;
    public bool IsSinglePageMode { get; set; }
    public double WindowWidth { get; set; } = 1220;
    public double WindowHeight { get; set; } = 820;
    public bool IsMaximized { get; set; }
    public List<RecentFileEntry> RecentFiles { get; set; } = [];
}
