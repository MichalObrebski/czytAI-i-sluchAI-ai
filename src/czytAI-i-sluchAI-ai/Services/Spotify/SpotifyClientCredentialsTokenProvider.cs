using System.Net.Http;
using System.Text.Json;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Gets Spotify access tokens with the Client Credentials flow: the app signs in as itself
/// with its client id and secret, without any user sign-in.
/// </summary>
/// <remarks>
/// Such a token works for public catalog data (for example, search) but not for anything
/// tied to a user account, such as listing the user's devices or controlling playback.
/// Tokens are valid for about an hour; a new one is requested automatically before that.
/// </remarks>
public sealed class SpotifyClientCredentialsTokenProvider : ISpotifyAccessTokenProvider
{
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";

    // A token is renewed slightly before it expires, so it cannot run out mid-request.
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);

    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly HttpClient _httpClient;

    // Only one caller at a time may request a token; the others wait and reuse the result.
    private readonly SemaphoreSlim _lock = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public SpotifyClientCredentialsTokenProvider(string clientId, string clientSecret, HttpClient httpClient)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecret);

        _clientId = clientId;
        _clientSecret = clientSecret;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt - ExpiryMargin)
            {
                return _accessToken;
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _clientId,
                ["client_secret"] = _clientSecret,
            });
            using var response = await _httpClient.PostAsync(TokenEndpoint, content, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Failed to get Spotify token ({(int)response.StatusCode}): {body}");
            }

            using var json = JsonDocument.Parse(body);
            _accessToken = json.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("Spotify returned an empty access token.");
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(json.RootElement.GetProperty("expires_in").GetInt32());
            return _accessToken;
        }
        finally
        {
            _lock.Release();
        }
    }
}
