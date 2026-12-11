using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using czytAI_i_sluchAI_ai.MVVM.ViewModels;

namespace czytAI_i_sluchAI_ai.MVVM.Views;

/// <summary>
/// Main window. Logic lives in <see cref="MainViewModel"/>; this class only handles what
/// needs the window itself: the global Ctrl+0 hotkey (it needs the window handle),
/// scrolling and keyboard focus.
/// </summary>
public partial class MainWindow : Window
{
    private const int HotKeyId = 9001;
    private const uint ModControl = 0x0002;
    private const uint Vk0 = 0x30;
    private const int WmHotKey = 0x0312;

    private readonly MainViewModel _viewModel;
    private HwndSource? _windowSource;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        // The hotkey works system-wide, even while the window is minimized or in the background.
        _windowSource = (HwndSource)PresentationSource.FromVisual(this)!;
        _windowSource.AddHook(WindowMessageHook);

        var handle = new WindowInteropHelper(this).Handle;
        if (!RegisterHotKey(handle, HotKeyId, ModControl, Vk0))
        {
            var error = Marshal.GetLastWin32Error();
            _viewModel.AppendLine($"System Error: Could not register Ctrl+0 hotkey (code {error}).");
            _viewModel.AppendLine();
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        UnregisterHotKey(handle, HotKeyId);
        _windowSource?.RemoveHook(WindowMessageHook);
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotKey && wParam.ToInt32() == HotKeyId)
        {
            _viewModel.SendPresetPromptCommand.Execute(null);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ConversationTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Keeps the newest message visible.
        ConversationTextBox.ScrollToEnd();
    }

    private void PromptTextBox_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // The prompt box is enabled once the agent is ready; focusing it lets the user type right away.
        if (PromptTextBox.IsEnabled)
        {
            PromptTextBox.Focus();
        }
    }
}
