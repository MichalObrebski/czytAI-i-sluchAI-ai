using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Signs the user in to Spotify (Authorization Code Flow with PKCE), keeps the token in
/// LocalAppData and refreshes it automatically when it expires.
/// </summary>
/// <remarks>
/// A user token is needed to control playback on the user's devices
/// (<see cref="SpotifyConnectPlayer"/>). Spotify allows that only for Premium accounts, and an
/// app in development mode only for users added in the dashboard's User Management.
/// The redirect URI must be registered in the app's settings in the Spotify dashboard.
/// </remarks>
public sealed class SpotifyUserAuthenticator : ISpotifyAccessTokenProvider
{
    public const string DefaultRedirectUri = "http://127.0.0.1:5000/callback";
    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    // Controlling playback and the queue, and reading the player state, the queue and the
    // devices (SpotifyConnectPlayer picks a device when none is active).
    // A cached token with other scopes is not reused, so changing this asks the user once more.
    private const string RequiredScopes =
        "user-modify-playback-state user-read-playback-state user-read-currently-playing user-top-read user-read-recently-played user-library-read";
    private static readonly TimeSpan ExpirySafetyMargin = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InteractiveAuthTimeout = TimeSpan.FromMinutes(3);

    private readonly HttpClient _httpClient;
    private readonly string _clientId;
    private readonly Uri _redirectUri;
    private readonly string _tokenCachePath;
    private readonly ILogger<SpotifyUserAuthenticator> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private CachedToken? _cachedToken;

    public SpotifyUserAuthenticator(
        HttpClient httpClient,
        string clientId,
        string? redirectUri = null,
        string? tokenCachePath = null,
        ILogger<SpotifyUserAuthenticator>? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new ArgumentException("Spotify client ID is required.", nameof(clientId));
        }

        _clientId = clientId.Trim();
        _redirectUri = ValidateRedirectUri(string.IsNullOrWhiteSpace(redirectUri) ? DefaultRedirectUri : redirectUri.Trim());
        _tokenCachePath = tokenCachePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai",
            "spotify-token.json");
        _logger = logger ?? NullLogger<SpotifyUserAuthenticator>.Instance;
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            _cachedToken ??= LoadCachedToken();

            if (!forceRefresh && IsAccessTokenValid(_cachedToken))
            {
                return _cachedToken!.AccessToken;
            }

            if (_cachedToken is not null && !string.IsNullOrWhiteSpace(_cachedToken.RefreshToken))
            {
                var refreshed = await TryRefreshTokenAsync(_cachedToken.RefreshToken, cancellationToken);
                if (refreshed is not null)
                {
                    _cachedToken = refreshed;
                    SaveCachedToken(refreshed);
                    return refreshed.AccessToken;
                }

                DeleteCachedToken();
                _cachedToken = null;
            }

            var interactiveToken = await AuthorizeInteractivelyAsync(cancellationToken);
            _cachedToken = interactiveToken;
            SaveCachedToken(interactiveToken);
            return interactiveToken.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private bool IsAccessTokenValid(CachedToken? token)
    {
        return token is not null
            && string.Equals(token.ClientId, _clientId, StringComparison.Ordinal)
            && string.Equals(token.Scope, RequiredScopes, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(token.AccessToken)
            && token.ExpiresAtUtc > DateTimeOffset.UtcNow.Add(ExpirySafetyMargin);
    }

    private async Task<CachedToken?> TryRefreshTokenAsync(string refreshToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = _clientId,
            })
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Spotify: cached refresh token was rejected ({StatusCode}); re-authenticating.",
                (int)response.StatusCode);
            return null;
        }

        return ParseTokenResponse(body, fallbackRefreshToken: refreshToken);
    }

    private async Task<CachedToken> AuthorizeInteractivelyAsync(CancellationToken cancellationToken)
    {
        string codeVerifier = GenerateBase64UrlRandom(64);
        string codeChallenge = ComputeCodeChallenge(codeVerifier);
        string expectedState = GenerateBase64UrlRandom(24);

        string authorizeUrl =
            $"{AuthorizeEndpoint}" +
            $"?client_id={Uri.EscapeDataString(_clientId)}" +
            $"&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(_redirectUri.OriginalString)}" +
            $"&code_challenge_method=S256" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&scope={Uri.EscapeDataString(RequiredScopes)}" +
            $"&state={Uri.EscapeDataString(expectedState)}";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(InteractiveAuthTimeout);

        var bindAddress = IPAddress.TryParse(_redirectUri.Host, out var parsedIp)
            ? parsedIp
            : IPAddress.Loopback;
        var listener = new TcpListener(bindAddress, _redirectUri.Port);
        listener.Start();
        try
        {
            _logger.LogInformation(
                "Spotify: opening browser for one-time authorization (redirect URI: {RedirectUri}).",
                _redirectUri);

            Process.Start(new ProcessStartInfo
            {
                FileName = authorizeUrl,
                UseShellExecute = true
            });

            string authorizationCode;
            try
            {
                authorizationCode = await WaitForAuthorizationCodeAsync(listener, expectedState, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for Spotify authorization callback.");
            }
            var token = await ExchangeAuthorizationCodeAsync(authorizationCode, codeVerifier, cancellationToken);
            _logger.LogInformation("Spotify: user authorization complete.");
            return token;
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task<string> WaitForAuthorizationCodeAsync(
        TcpListener listener,
        string expectedState,
        CancellationToken cancellationToken)
    {
        string expectedPath = _redirectUri.AbsolutePath.TrimEnd('/');

        while (true)
        {
            var client = await listener.AcceptTcpClientAsync(cancellationToken);

            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
            {
                string? requestLine = await reader.ReadLineAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    continue;
                }

                // Drain remaining request headers before responding.
                while (true)
                {
                    string? headerLine = await reader.ReadLineAsync(cancellationToken);
                    if (string.IsNullOrEmpty(headerLine))
                    {
                        break;
                    }
                }

                string[] parts = requestLine.Split(' ');
                if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHttpResponseAsync(stream, "405 Method Not Allowed", "Method not allowed.", cancellationToken);
                    continue;
                }

                var requestUri = new Uri(_redirectUri, parts[1]);
                if (!string.Equals(requestUri.AbsolutePath.TrimEnd('/'), expectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHttpResponseAsync(stream, "404 Not Found", "Not found.", cancellationToken);
                    continue;
                }

                var queryParams = ParseQueryString(requestUri.Query);

                if (queryParams.TryGetValue("error", out var error))
                {
                    await WriteHttpResponseAsync(
                        stream,
                        "400 Bad Request",
                        $"<html><body><h2>Spotify authorization failed</h2><p>{WebUtility.HtmlEncode(error)}</p></body></html>",
                        cancellationToken);
                    throw new InvalidOperationException($"Spotify authorization denied or failed: {error}");
                }

                if (!queryParams.TryGetValue("state", out var state) || !string.Equals(state, expectedState, StringComparison.Ordinal))
                {
                    await WriteHttpResponseAsync(
                        stream,
                        "400 Bad Request",
                        "<html><body><h2>Spotify authorization failed</h2><p>State mismatch. Please retry.</p></body></html>",
                        cancellationToken);
                    throw new InvalidOperationException("Spotify OAuth state mismatch.");
                }

                if (!queryParams.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                {
                    await WriteHttpResponseAsync(
                        stream,
                        "400 Bad Request",
                        "<html><body><h2>Spotify authorization failed</h2><p>Missing authorization code.</p></body></html>",
                        cancellationToken);
                    throw new InvalidOperationException("Spotify callback did not contain an authorization code.");
                }

                await WriteHttpResponseAsync(
                    stream,
                    "200 OK",
                    "<html><body><h2>Spotify connected!</h2><p>You can close this tab and return to the app.</p></body></html>",
                    cancellationToken);

                return code;
            }
        }
    }

    private async Task<CachedToken> ExchangeAuthorizationCodeAsync(
        string code,
        string codeVerifier,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = _redirectUri.OriginalString,
                ["client_id"] = _clientId,
                ["code_verifier"] = codeVerifier,
            })
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Failed to exchange Spotify authorization code ({(int)response.StatusCode}): {body}");
        }

        return ParseTokenResponse(body, fallbackRefreshToken: null);
    }

    private CachedToken ParseTokenResponse(string json, string? fallbackRefreshToken)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string accessToken = root.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Spotify token response did not include an access_token.");
        int expiresInSeconds = root.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out var seconds)
            ? seconds
            : 3600;
        string? refreshToken = root.TryGetProperty("refresh_token", out var refreshEl) && refreshEl.ValueKind == JsonValueKind.String
            ? refreshEl.GetString()
            : fallbackRefreshToken;

        return new CachedToken
        {
            ClientId = _clientId,
            Scope = RequiredScopes,
            AccessToken = accessToken,
            RefreshToken = refreshToken ?? string.Empty,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds),
        };
    }

    private CachedToken? LoadCachedToken()
    {
        try
        {
            if (!File.Exists(_tokenCachePath))
            {
                return null;
            }

            string json = File.ReadAllText(_tokenCachePath);
            var token = JsonSerializer.Deserialize<CachedToken>(json);
            if (token is null
                || !string.Equals(token.ClientId, _clientId, StringComparison.Ordinal)
                || !string.Equals(token.Scope, RequiredScopes, StringComparison.Ordinal))
            {
                return null;
            }

            return token;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify: could not read cached token; re-authenticating.");
            return null;
        }
    }

    private void SaveCachedToken(CachedToken token)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_tokenCachePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(token, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_tokenCachePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify: failed to persist token cache to {Path}.", _tokenCachePath);
        }
    }

    private void DeleteCachedToken()
    {
        try
        {
            if (File.Exists(_tokenCachePath))
            {
                File.Delete(_tokenCachePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spotify: failed to delete invalid token cache.");
        }
    }

    private static Uri ValidateRedirectUri(string redirectUri)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
            || (!uri.IsLoopback && !string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                $"SPOTIFY_REDIRECT_URI must be a local http loopback URI (e.g. {DefaultRedirectUri}).",
                nameof(redirectUri));
        }

        return uri;
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        string status,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(htmlBody);
        string headers =
            $"HTTP/1.1 {status}\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);

        await stream.WriteAsync(headerBytes, cancellationToken);
        await stream.WriteAsync(bodyBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = pair.IndexOf('=');
            if (idx < 0)
            {
                result[Uri.UnescapeDataString(pair.Replace('+', ' '))] = string.Empty;
            }
            else
            {
                string key = Uri.UnescapeDataString(pair[..idx].Replace('+', ' '));
                string value = Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
                result[key] = value;
            }
        }

        return result;
    }

    private static string GenerateBase64UrlRandom(int byteCount)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Base64UrlEncode(bytes);
    }

    private static string ComputeCodeChallenge(string codeVerifier)
    {
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private sealed class CachedToken
    {
        [JsonPropertyName("client_id")]
        public string ClientId { get; set; } = string.Empty;

        [JsonPropertyName("scope")]
        public string Scope { get; set; } = string.Empty;

        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; } = string.Empty;

        [JsonPropertyName("refresh_token")]
        public string RefreshToken { get; set; } = string.Empty;

        [JsonPropertyName("expires_at_utc")]
        public DateTimeOffset ExpiresAtUtc { get; set; }
    }
}
