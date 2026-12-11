using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using czytAI_i_sluchAI_ai.Infrastructure.Input;
using czytAI_i_sluchAI_ai.MVVM.ViewModels;

namespace czytAI_i_sluchAI_ai.MVVM.Views;

/// <summary>
/// Main window. Logic lives in <see cref="MainViewModel"/>; this class only handles what
/// needs the window itself: the global hotkey, scrolling and keyboard focus.
/// </summary>
public partial class MainWindow : Window
{
    // Shortcut that sends the preset prompt from anywhere in Windows.
    private const ModifierKeys PresetHotKeyModifiers = ModifierKeys.Control;
    private const Key PresetHotKey = Key.D0;

    private readonly MainViewModel _viewModel;
    private GlobalHotKey? _presetHotKey;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        // The hotkey needs the window handle, which exists only from this point on.
        try
        {
            _presetHotKey = new GlobalHotKey(this, PresetHotKeyModifiers, PresetHotKey);
            _presetHotKey.Pressed += () => _viewModel.SendPresetPromptCommand.Execute(null);
        }
        catch (Win32Exception ex)
        {
            _viewModel.ShowSystemError($"{ex.Message} (code {ex.NativeErrorCode})");
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _presetHotKey?.Dispose();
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
