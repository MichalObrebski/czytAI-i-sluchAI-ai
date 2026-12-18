using System.IO;
using System.Text.Json;

using CzytAI.AgentApp.Models;

namespace CzytAI.AgentApp.Services;

/// <summary>
/// Persists <see cref="AgentState"/> independently in <c>agent_state.json</c>.
/// </summary>
public sealed class AgentStateService {
    private static readonly JsonSerializerOptions JsonOptions = new() {
        WriteIndented = true
    };

    private readonly string _stateFilePath;

    public AgentStateService(string? customDirectory = null) {
        string dir = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai");
        _stateFilePath = Path.Combine(dir, "agent_state.json");
    }

    public AgentState Load() {
        try {
            if (!File.Exists(_stateFilePath)) {
                return new AgentState();
            }

            string json = File.ReadAllText(_stateFilePath);
            AgentState? state = JsonSerializer.Deserialize<AgentState>(json, JsonOptions);
            return state ?? new AgentState();
        }
        catch {
            return new AgentState();
        }
    }

    public void Save(AgentState state) {
        ArgumentNullException.ThrowIfNull(state);

        try {
            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(_stateFilePath, json);
        }
        catch {
            // Ignore persistence failures so companion operation is never interrupted.
        }
    }
}
