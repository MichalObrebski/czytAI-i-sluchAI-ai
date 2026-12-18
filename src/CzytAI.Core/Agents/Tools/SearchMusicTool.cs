using System.Text.Json;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Music;
using CzytAI.Core.Music;

namespace CzytAI.Core.Agents.Tools;

/// <summary>
/// Lets the model look up a track's details (artist, album, link) without playing it.
/// </summary>
public sealed class SearchMusicTool : IAgentTool {
    private readonly IMusicCatalog _musicCatalog;
    private readonly AiMusicCatalogService? _aiCatalog;

    public SearchMusicTool(IMusicCatalog musicCatalog, AiMusicCatalogService? aiCatalog = null) {
        _musicCatalog = musicCatalog ?? throw new ArgumentNullException(nameof(musicCatalog));
        _aiCatalog = aiCatalog;
    }

    public string Name => "search_music";

    public string Description => "Searches the active music provider for a track by name and returns the top result's details including artist, album, and link.";

    public object ParametersSchema => new {
        type = "object",
        properties = new {
            query = new {
                type = "string",
                description = "The name of the song or track to search for, optionally including the artist."
            }
        },
        required = new[] { "query" }
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
        if (_aiCatalog is { IsEnabled: true }) {
            return "AI-mode is currently enabled. Do not use search_music; call search_ai_catalog instead to select only verified AI-generated tracks.";
        }

        string? query = arguments.GetString("query");
        if (query is null) {
            return "Error: Missing or empty 'query' parameter.";
        }

        return await _musicCatalog.SearchRawJsonAsync(query, cancellationToken);
    }
}
