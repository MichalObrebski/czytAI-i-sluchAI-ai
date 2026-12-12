using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace czytAI_i_sluchAI_ai.Infrastructure.Input;

/// <summary>
/// A system-wide keyboard shortcut: it fires even while the window is minimized or another
/// application has focus. Windows delivers it as a message to the window it is registered for.
/// </summary>
public sealed class GlobalHotKey : IDisposable
{
    private const int WmHotKey = 0x0312;

    // Any id unique within the window; only one hotkey per instance is registered.
    private const int HotKeyId = 9001;

    private readonly HwndSource _source;
    private bool _disposed;

    /// <summary>
    /// Registers the shortcut for the window. The window must already have a handle,
    /// so call this from <see cref="Window.SourceInitialized"/> or later.
    /// </summary>
    /// <exception cref="Win32Exception">The shortcut is taken by another application.</exception>
    public GlobalHotKey(Window window, ModifierKeys modifiers, Key key)
    {
        ArgumentNullException.ThrowIfNull(window);

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("The window has no handle yet; register the hotkey after SourceInitialized.");
        }

        if (!RegisterHotKey(handle, HotKeyId, (uint)modifiers, (uint)KeyInterop.VirtualKeyFromKey(key)))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not register the {modifiers}+{key} hotkey.");
        }

        _source = HwndSource.FromHwnd(handle);
        _source.AddHook(WindowMessageHook);
    }

    /// <summary>Raised on the UI thread each time the shortcut is pressed.</summary>
    public event Action? Pressed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _source.RemoveHook(WindowMessageHook);
        UnregisterHotKey(_source.Handle, HotKeyId);
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotKey && wParam.ToInt32() == HotKeyId)
        {
            Pressed?.Invoke();
            handled = true;
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
