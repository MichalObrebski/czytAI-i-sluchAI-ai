using System.IO;
using System.Text.Json;
using czytAI_i_sluchAI_ai.PdfReader.Models;

namespace czytAI_i_sluchAI_ai.PdfReader.Services;

public sealed class AppStateService
{
    private const int MaxRecentFiles = 12;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _stateFilePath;

    public AppStateService(string? customDirectory = null)
    {
        string dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai");
        _stateFilePath = Path.Combine(dir, "state.json");
    }

    public AppState Load()
    {
        try
        {
            if (!File.Exists(_stateFilePath))
            {
                return new AppState();
            }

            string json = File.ReadAllText(_stateFilePath);
            AppState? state = JsonSerializer.Deserialize<AppState>(json, JsonOptions);
            if (state is null)
            {
                return new AppState();
            }

            state.RecentFiles ??= [];
            return state;
        }
        catch
        {
            return new AppState();
        }
    }

    public void Save(AppState state)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(_stateFilePath, json);
        }
        catch
        {
            // Ignore persistence failures so reading is never interrupted.
        }
    }

    public void RecordOpenedFile(AppState state, string filePath, int pageIndex, double zoom)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch
        {
            fullPath = filePath;
        }

        state.RecentFiles.RemoveAll(r =>
            string.Equals(r.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));

        state.RecentFiles.Insert(0, new RecentFileEntry
        {
            FilePath = fullPath,
            LastPageIndex = Math.Max(0, pageIndex),
            LastZoom = Math.Clamp(zoom, 0.25, 5.0),
            LastOpenedUtc = DateTime.UtcNow
        });

        if (state.RecentFiles.Count > MaxRecentFiles)
        {
            state.RecentFiles.RemoveRange(MaxRecentFiles, state.RecentFiles.Count - MaxRecentFiles);
        }
    }

    public RecentFileEntry? FindRecentFile(AppState state, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch
        {
            fullPath = filePath;
        }

        return state.RecentFiles.FirstOrDefault(r =>
            string.Equals(r.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
    }
}
