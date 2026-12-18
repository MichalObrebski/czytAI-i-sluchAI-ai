using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

using Microsoft.Win32;

namespace CzytAI.Music.Spotify;

/// <summary>
/// Checks whether Windows can open <c>spotify:</c> links, i.e. whether the Spotify desktop
/// app is installed. Returns <c>false</c> on non-Windows platforms.
/// </summary>
/// <remarks>
/// Opening a <c>spotify:</c> link without a handler makes Windows offer the Microsoft Store
/// instead. A registry key alone is not proof of a handler: uninstalling Spotify can leave an
/// empty <c>spotify</c> key behind, so the check looks for an actual command or app.
/// </remarks>
public static class SpotifyDesktopApp {
    private const int AssocfIsProtocol = 0x1000;
    private const int AssocstrAppId = 21;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    [SupportedOSPlatform("windows")]
    private static extern int AssocQueryString(int flags, int str, string assoc, string? extra, StringBuilder? output, ref uint outputLength);

    public static bool IsInstalled() =>
        OperatingSystem.IsWindows() && (HasClassicInstallerHandler() || HasStoreAppHandler());

    /// <summary>
    /// The installer from spotify.com registers an open command for the protocol.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static bool HasClassicInstallerHandler() {
        using var command = Registry.ClassesRoot.OpenSubKey(@"spotify\shell\open\command");
        return command?.GetValue(null) is string value && !string.IsNullOrWhiteSpace(value);
    }

    /// <summary>
    /// The Microsoft Store version declares the protocol in its package instead of the
    /// registry; Windows reports it as the app that handles the protocol.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static bool HasStoreAppHandler() {
        uint length = 1024;
        var output = new StringBuilder((int)length);
        return AssocQueryString(AssocfIsProtocol, AssocstrAppId, "spotify", null, output, ref length) == 0
            && output.Length > 0;
    }
}
