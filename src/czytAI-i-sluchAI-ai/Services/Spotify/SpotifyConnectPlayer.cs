using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace czytAI_i_sluchAI_ai.Services.Spotify;

/// <summary>
/// Starts playback through the Spotify Web API (Spotify Connect) on one of the user's devices,
/// such as a phone, a speaker or the desktop app, without opening anything on this computer.
/// </summary>
/// <remarks>
/// Requires a user token (<see cref="SpotifyUserAuthenticator"/>) and a Premium account.
/// Without a configured device, Spotify plays on the active device. When none is active
/// (Spotify is open but has not played anything recently), the player picks one of the
/// user's devices by id; when Spotify is not open anywhere, it starts the desktop app first.
/// </remarks>
public sealed class SpotifyConnectPlayer : ISpotifyPlayer
{
    // The desktop app needs a few seconds after start before it shows up as a Connect device.
    private static readonly TimeSpan DesktopAppStartTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DevicePollInterval = TimeSpan.FromSeconds(1);

    private readonly SpotifyWebApiClient _api;
    private readonly string? _deviceId;
    private readonly ILogger<SpotifyConnectPlayer> _logger;

    /// <param name="deviceId">
    /// Device to play on. When empty, Spotify uses the device that is currently active.
    /// </param>
    public SpotifyConnectPlayer(SpotifyWebApiClient api, string? deviceId = null, ILogger<SpotifyConnectPlayer>? logger = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _logger = logger ?? NullLogger<SpotifyConnectPlayer>.Instance;
    }

    public async Task<PlaybackResult> PlayAsync(SpotifyTrack track, CancellationToken cancellationToken)
    {
        var (status, errorBody) = await SendPlayAsync(track, _deviceId, cancellationToken);
        if (status is null)
        {
            return Played(track);
        }

        // No active device: Spotify does not pick one by itself, so choose one and play there.
        if (status == HttpStatusCode.NotFound && _deviceId is null)
        {
            var device = await FindDeviceAsync(cancellationToken)
                ?? await StartDesktopAppAndWaitForDeviceAsync(cancellationToken);
            if (device is null)
            {
                return new PlaybackResult(false,
                    $"Could not play {track.Label}: Spotify is not open on any device. Open Spotify (desktop app, phone, or web player at open.spotify.com) and try again.");
            }

            _logger.LogInformation("Spotify: no active device; playing on {Device} ({Type}).", device.Name, device.Type);
            (status, errorBody) = await SendPlayAsync(track, device.Id, cancellationToken);
            if (status is null)
            {
                return Played(track, device.Name);
            }
        }

        _logger.LogWarning("Spotify: playback request failed with {StatusCode} {Status}. {Body}", (int)status, status, errorBody);
        string label = track.Label;
        string message = status switch
        {
            HttpStatusCode.NotFound =>
                $"Could not play {label}: the Spotify device was not found. Open Spotify on the device you want to play on and try again.",
            HttpStatusCode.Forbidden when errorBody.Contains("PREMIUM_REQUIRED", StringComparison.OrdinalIgnoreCase) =>
                $"Could not play {label}: Spotify Premium is required for remote API playback.",
            _ => $"Spotify playback API call failed: {(int)status} {status}.",
        };
        return new PlaybackResult(false, message);
    }

    private PlaybackResult Played(SpotifyTrack track, string? deviceName = null)
    {
        _logger.LogInformation("Spotify: playing {Track} ({Uri}) via Web API.", track.Label, track.AppUri);
        return new PlaybackResult(true, deviceName is null
            ? $"Now playing {track.Label} on Spotify."
            : $"Now playing {track.Label} on Spotify ({deviceName}).");
    }

    /// <summary>Asks Spotify to play the track; returns null on success, else the status and body.</summary>
    private async Task<(HttpStatusCode? Status, string Body)> SendPlayAsync(SpotifyTrack track, string? deviceId, CancellationToken cancellationToken)
    {
        string url = SpotifyWebApiClient.Endpoint("me/player/play")
            + (deviceId is null ? string.Empty : $"?device_id={Uri.EscapeDataString(deviceId)}");

        using var response = await _api.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(new { uris = new[] { track.AppUri } }) },
            cancellationToken);

        return response.IsSuccessStatusCode
            ? (null, string.Empty)
            : (response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>
    /// The device to play on when none is active: this computer's app first, then any other
    /// device that accepts commands. Null when Spotify is not open anywhere.
    /// </summary>
    private async Task<SpotifyDevice?> FindDeviceAsync(CancellationToken cancellationToken)
    {
        using var response = await _api.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, SpotifyWebApiClient.Endpoint("me/player/devices")),
            cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Spotify: listing devices failed with {StatusCode}. {Body}", (int)response.StatusCode, body);
            return null;
        }

        using var json = JsonDocument.Parse(body);
        var devices = json.RootElement.GetProperty("devices").EnumerateArray()
            .Where(d => !(d.TryGetProperty("is_restricted", out var r) && r.ValueKind == JsonValueKind.True))
            .Where(d => d.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            .Select(d => new SpotifyDevice(
                d.GetProperty("id").GetString()!,
                d.TryGetProperty("name", out var n) ? n.GetString() ?? "device" : "device",
                d.TryGetProperty("type", out var t) ? t.GetString() ?? "" : ""))
            .ToList();

        return devices.FirstOrDefault(d => d.Type.Equals("Computer", StringComparison.OrdinalIgnoreCase))
            ?? devices.FirstOrDefault();
    }

    /// <summary>
    /// Starts the Spotify desktop app, when installed, and waits until it shows up as a device.
    /// </summary>
    private async Task<SpotifyDevice?> StartDesktopAppAndWaitForDeviceAsync(CancellationToken cancellationToken)
    {
        if (!SpotifyDesktopApp.IsInstalled())
        {
            return null;
        }

        _logger.LogInformation("Spotify: no device available; starting the Spotify desktop app.");
        Process.Start(new ProcessStartInfo { FileName = "spotify:", UseShellExecute = true });

        var deadline = DateTime.UtcNow + DesktopAppStartTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(DevicePollInterval, cancellationToken);
            if (await FindDeviceAsync(cancellationToken) is { } device)
            {
                return device;
            }
        }

        _logger.LogWarning("Spotify: the desktop app did not show up as a device within {Seconds} s.", DesktopAppStartTimeout.TotalSeconds);
        return null;
    }

    private sealed record SpotifyDevice(string Id, string Name, string Type);
}
