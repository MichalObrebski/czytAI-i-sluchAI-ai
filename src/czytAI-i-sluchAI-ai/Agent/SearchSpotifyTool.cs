using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using czytAI_i_sluchAI_ai.Spotify;

namespace czytAI_i_sluchAI_ai.Agent;

/// <summary>
/// A tool that allows the AI agent to search Spotify for a specific track.
/// </summary>
public sealed class SearchSpotifyTool : IAgentTool
{
    private readonly HttpClient _httpClient;
    private readonly SpotifyAuthService _authService;

    public SearchSpotifyTool(HttpClient httpClient, SpotifyAuthService authService)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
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
        if (!arguments.TryGetProperty("query", out var queryElement) || string.IsNullOrWhiteSpace(queryElement.GetString()))
        {
            return "Error: Missing or empty 'query' parameter.";
        }

        string query = queryElement.GetString()!;

        try
        {
            string url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
            using var response = await SendAuthorizedAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return $"Spotify API call failed with status: {response.StatusCode}.";
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return $"An error occurred while calling the Spotify API: {ex.Message}";
        }
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(string url, CancellationToken cancellationToken)
    {
        string accessToken = await _authService.GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();

        string refreshedToken = await _authService.GetAccessTokenAsync(cancellationToken, forceRefresh: true);
        using var retryRequest = new HttpRequestMessage(HttpMethod.Get, url);
        retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
        return await _httpClient.SendAsync(retryRequest, cancellationToken);
    }
}
