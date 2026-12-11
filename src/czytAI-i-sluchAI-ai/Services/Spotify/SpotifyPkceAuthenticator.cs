using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Signs the user in to Spotify with the Authorization Code flow with PKCE and keeps the
/// resulting access token fresh.
/// </summary>
/// <remarks>
/// A user token is required for anything tied to the user's account (devices, playback);
/// an app-only (client credentials) token is rejected there. PKCE is the flow Spotify
/// recommends for desktop apps, because it does not need the client secret.
///
/// How a token is obtained, in order:
/// 1. the cached access token, while it is still valid;
/// 2. a refresh with the refresh token saved on disk by an earlier sign-in;
/// 3. an interactive sign-in: the browser opens Spotify's consent page and Spotify redirects
///    back to a small HTTP listener on the loopback address, which receives the code.
///
/// The redirect URI must be added to the app's settings in the Spotify developer dashboard.
/// </remarks>
public sealed class SpotifyPkceAuthenticator : ISpotifyAccessTokenProvider
{
    public const string DefaultRedirectUri = "http://127.0.0.1:5543/callback";

    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";

    // Permissions requested from the user. user-read-playback-state allows listing devices.
    private const string Scopes = "user-read-playback-state";

    // A token is renewed slightly before it expires, so it cannot run out mid-request.
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);

    // How long to wait for the user to finish signing in before giving up.
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(3);

    // How long a single browser connection may stay silent before it is dropped.
    private static readonly TimeSpan ConnectionReadTimeout = TimeSpan.FromSeconds(5);

    private readonly string _clientId;
    private readonly Uri _redirectUri;
    private readonly HttpClient _httpClient;
    private readonly ILogger<SpotifyPkceAuthenticator> _logger;
    private readonly string _refreshTokenPath;

    // Only one caller at a time may refresh or sign in; the others wait and reuse the result.
    private readonly SemaphoreSlim _lock = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public SpotifyPkceAuthenticator(
        string clientId,
        HttpClient httpClient,
        string redirectUri = DefaultRedirectUri,
        ILogger<SpotifyPkceAuthenticator>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new ArgumentException("Spotify client id is required.", nameof(clientId));
        }

        _clientId = clientId;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _redirectUri = new Uri(redirectUri);
        _logger = logger ?? NullLogger<SpotifyPkceAuthenticator>.Instance;

        if (!_redirectUri.IsLoopback)
        {
            throw new ArgumentException("The redirect URI must point to the loopback address (127.0.0.1).", nameof(redirectUri));
        }

        // The refresh token lets the app sign in silently on the next start. It is stored per
        // Windows user, outside the repository.
        _refreshTokenPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "czytAI-i-sluchAI-ai",
            "spotify_refresh_token");
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_accessToken is not null && DateTimeOffset.UtcNow < _accessTokenExpiresAt - ExpiryMargin)
            {
                return _accessToken;
            }

            string? refreshToken = LoadRefreshToken();
            if (refreshToken is not null)
            {
                try
                {
                    await RequestTokenAsync(new Dictionary<string, string>
                    {
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = refreshToken,
                        ["client_id"] = _clientId,
                    }, cancellationToken);
                    return _accessToken!;
                }
                catch (HttpRequestException ex)
                {
                    // A refresh token can be revoked or expire; signing in again replaces it.
                    _logger.LogWarning("Spotify: refreshing the token failed, signing in again. {Message}", ex.Message);
                }
            }

            await SignInInteractivelyAsync(cancellationToken);
            return _accessToken!;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SignInInteractivelyAsync(CancellationToken cancellationToken)
    {
        // PKCE: a random secret (verifier) stays in the app; only its hash (challenge) goes
        // to the browser. The code exchange later proves it is the same app that started it.
        string codeVerifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(64));
        string codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

        // The state value guards against a redirect that this sign-in did not start.
        string state = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

        string authorizeUrl = AuthorizeEndpoint
            + "?response_type=code"
            + $"&client_id={Uri.EscapeDataString(_clientId)}"
            + $"&scope={Uri.EscapeDataString(Scopes)}"
            + $"&redirect_uri={Uri.EscapeDataString(_redirectUri.OriginalString)}"
            + "&code_challenge_method=S256"
            + $"&code_challenge={codeChallenge}"
            + $"&state={state}";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SignInTimeout);

        // The listener must be running before the browser opens, or the redirect could be missed.
        var listener = new TcpListener(IPAddress.Loopback, _redirectUri.Port);
        listener.Start();
        try
        {
            // Spotify accepts the sign-in only if this exact URI is registered for the app, so
            // it is shown to make a "redirect_uri: Not matching configuration" error easy to fix.
            _logger.LogInformation(
                "Spotify: opening the browser to sign in. Redirect URI (must be registered exactly like this in the Spotify dashboard): {RedirectUri}",
                _redirectUri.OriginalString);
            Process.Start(new ProcessStartInfo { FileName = authorizeUrl, UseShellExecute = true });

            var query = await ReceiveRedirectQueryAsync(listener, timeout.Token);

            if (query.TryGetValue("error", out var error))
            {
                throw new InvalidOperationException($"Spotify sign-in was not completed: {error}.");
            }

            if (!query.TryGetValue("state", out var returnedState) || returnedState != state)
            {
                throw new InvalidOperationException("Spotify sign-in failed: the response does not match the request.");
            }

            if (!query.TryGetValue("code", out var code))
            {
                throw new InvalidOperationException("Spotify sign-in failed: no authorization code was returned.");
            }

            await RequestTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = _redirectUri.OriginalString,
                ["client_id"] = _clientId,
                ["code_verifier"] = codeVerifier,
            }, cancellationToken);

            _logger.LogInformation("Spotify: signed in.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Spotify sign-in timed out. Restart the app to try again.");
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Waits for the browser's redirect to the callback path and returns its query parameters.
    /// A raw TCP listener is used instead of HttpListener, which needs administrator rights
    /// (a URL reservation) to listen on 127.0.0.1.
    /// </summary>
    private async Task<Dictionary<string, string>> ReceiveRedirectQueryAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

            // Browsers may open a connection in advance and send nothing on it. Such a
            // connection is dropped after a short wait so it cannot block the real redirect.
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readTimeout.CancelAfter(ConnectionReadTimeout);

            // Only the request line is needed, e.g. "GET /callback?code=...&state=... HTTP/1.1".
            string? requestLine;
            try
            {
                requestLine = await reader.ReadLineAsync(readTimeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            string? target = requestLine?.Split(' ') is [_, var path, ..] ? path : null;

            bool isCallback = target is not null
                && target.Split('?')[0].Equals(_redirectUri.AbsolutePath, StringComparison.OrdinalIgnoreCase);

            // Browsers also ask for other paths (such as /favicon.ico); those are ignored.
            await WriteResponseAsync(stream, isCallback
                ? "Logowanie do Spotify zakończone. Możesz zamknąć tę kartę."
                : "Not found.", isCallback ? 200 : 404, cancellationToken);

            if (isCallback)
            {
                return ParseQuery(target!);
            }
        }
    }

    private static async Task WriteResponseAsync(Stream stream, string message, int statusCode, CancellationToken cancellationToken)
    {
        byte[] body = Encoding.UTF8.GetBytes(
            $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body><p>{WebUtility.HtmlEncode(message)}</p></body></html>");
        string status = statusCode == 200 ? "200 OK" : "404 Not Found";
        byte[] header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");

        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }

    private static Dictionary<string, string> ParseQuery(string target)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        int questionMark = target.IndexOf('?');
        if (questionMark < 0)
        {
            return result;
        }

        foreach (var pair in target[(questionMark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            result[Uri.UnescapeDataString(parts[0])] = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        }

        return result;
    }

    /// <summary>
    /// Calls Spotify's token endpoint and stores the returned tokens.
    /// Used both to exchange an authorization code and to refresh a token.
    /// </summary>
    private async Task RequestTokenAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await _httpClient.PostAsync(TokenEndpoint, content, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Spotify token request failed ({(int)response.StatusCode}): {body}");
        }

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;

        _accessToken = root.GetProperty("access_token").GetString();
        _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32());

        // Spotify may rotate the refresh token; the newest one must be kept, or the next
        // refresh fails.
        if (root.TryGetProperty("refresh_token", out var refreshToken) && refreshToken.GetString() is { Length: > 0 } newRefreshToken)
        {
            SaveRefreshToken(newRefreshToken);
        }
    }

    private string? LoadRefreshToken()
    {
        try
        {
            return File.Exists(_refreshTokenPath) ? File.ReadAllText(_refreshTokenPath).Trim() : null;
        }
        catch (IOException ex)
        {
            _logger.LogWarning("Spotify: could not read the saved refresh token. {Message}", ex.Message);
            return null;
        }
    }

    private void SaveRefreshToken(string refreshToken)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_refreshTokenPath)!);
            File.WriteAllText(_refreshTokenPath, refreshToken);
        }
        catch (IOException ex)
        {
            // Not fatal: the app still works, it just asks the user to sign in again next time.
            _logger.LogWarning("Spotify: could not save the refresh token. {Message}", ex.Message);
        }
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
