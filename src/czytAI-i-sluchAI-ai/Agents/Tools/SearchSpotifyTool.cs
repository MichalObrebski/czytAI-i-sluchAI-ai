using System.Text.Json;
using czytAI_i_sluchAI_ai.Services.Spotify;

namespace czytAI_i_sluchAI_ai.Agents.Tools;

/// <summary>
/// Lets the model look up a track's details (artist, album, link) without playing it.
/// </summary>
public sealed class SearchSpotifyTool : IAgentTool
{
    private readonly SpotifyWebApiClient _spotify;
    private readonly AiMusicCatalogService? _aiCatalog;

    public SearchSpotifyTool(SpotifyWebApiClient spotify, AiMusicCatalogService? aiCatalog = null)
    {
        _spotify = spotify ?? throw new ArgumentNullException(nameof(spotify));
        _aiCatalog = aiCatalog;
    }

    public string Name => "search_spotify_track";

    public string Description => "Searches Spotify for a track by name and returns the top result's details including artist, album, and Spotify URL.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            query = new
            {
                type = "string",
                description = "The name of the song or track to search for, optionally including the artist."
            }
        },
        required = new[] { "query" }
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (_aiCatalog is { IsEnabled: true })
        {
            return "AI-mode is currently enabled. Do not use search_spotify_track; call search_ai_catalog instead to select only verified AI-generated tracks on Spotify.";
        }

        string? query = arguments.GetString("query");
        if (query is null)
        {
            return "Error: Missing or empty 'query' parameter.";
        }

        // The raw response goes to the model, which reads the fields it needs from it.
        // Errors are reported to the model by Agent, like for every other tool.
        return await _spotify.SearchTrackJsonAsync(query, cancellationToken);
    }
}
