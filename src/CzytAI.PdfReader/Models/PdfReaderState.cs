namespace CzytAI.PdfReader.Models;

public sealed class RecentFileEntry {
    public string FilePath { get; set; } = string.Empty;
    public int LastPageIndex { get; set; }
    public double LastZoom { get; set; } = 1.0;
    public DateTime LastOpenedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PdfReaderState {
    public bool IsDarkTheme { get; set; }
    public bool IsNightReadingMode { get; set; }
    public bool IsSidebarOpen { get; set; } = true;
    public bool IsSinglePageMode { get; set; }
    public int? PageWindowSize { get; set; }
    public double WindowWidth { get; set; } = 1220;
    public double WindowHeight { get; set; } = 820;
    public bool IsMaximized { get; set; }
    public List<RecentFileEntry> RecentFiles { get; set; } = [];
}
