using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

using CzytAI.AgentApp.Controls;
using CzytAI.AgentApp.Models;
using CzytAI.AgentApp.Services;
using CzytAI.AgentApp.ViewModels;
using CzytAI.Core.Music;
using CzytAI.Ui.Shared.Native;

namespace CzytAI.AgentApp.Views;

/// <summary>
/// Standalone AI Soundtrack Companion window. Independent of any PDF or host reader app.
/// </summary>
public partial class AgentWindow : Window {
    private readonly MainViewModel _viewModel;
    private readonly AgentStateService _stateService;
    private readonly AgentState _agentState;
    private readonly OverdriveEffectsController _overdriveFx;

    private bool _isDarkTheme;
    private bool _suppressUiEvents;

    public AgentWindow(
        MainViewModel viewModel,
        AgentStateService stateService,
        AgentState agentState) {
        InitializeComponent();

        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _stateService = stateService ?? throw new ArgumentNullException(nameof(stateService));
        _agentState = agentState ?? throw new ArgumentNullException(nameof(agentState));
        _overdriveFx = new OverdriveEffectsController(RootShakeTransform, OverdriveFxCanvas);

        DataContext = _viewModel;
        _viewModel.ChatMessageAdded += OnChatMessageAdded;

        RestorePreferences();

        SourceInitialized += (_, _) => WindowTitleBarHelper.ApplyDarkTitleBar(this, App.IsDarkTheme);
    }

    private void RestorePreferences() {
        _isDarkTheme = _agentState.IsDarkTheme;
        _viewModel.IsAutoSyncEnabled = _agentState.IsAutoSyncEnabled;

        if (!string.IsNullOrWhiteSpace(_agentState.PersonalizationStrength)) {
            _viewModel.PersonalizationStrength = UserTasteProfileService.ParseStrength(
                _agentState.PersonalizationStrength,
                _viewModel.PersonalizationStrength);
        }

        if (_agentState.IsInstrumentalOnly.HasValue) {
            _viewModel.IsInstrumentalOnly = _agentState.IsInstrumentalOnly.Value;
        }

        if (_agentState.IsAiModeEnabled.HasValue) {
            _viewModel.IsAiModeEnabled = _agentState.IsAiModeEnabled.Value;
        }

        if (!string.IsNullOrWhiteSpace(_agentState.AiMusicStyle)) {
            _viewModel.SetAiStyle(AiMusicCatalogService.ParseStyle(
                _agentState.AiMusicStyle,
                _viewModel.SelectedAiStyle.Value));
        }

        if (_agentState.AiPlaylistUrls is not null) {
            _viewModel.AiPlaylistUrls = _agentState.AiPlaylistUrls;
        }

        _viewModel.IsQueueExpanded = _agentState.IsQueueExpanded;
        _viewModel.IsAlwaysOnTop = _agentState.IsAlwaysOnTop;

        if (_agentState.WindowWidth >= MinWidth && _agentState.WindowHeight >= MinHeight) {
            Width = _agentState.WindowWidth;
            Height = _agentState.WindowHeight;
        }

        if (_agentState.WindowLeft is double left && _agentState.WindowTop is double top
            && double.IsFinite(left) && double.IsFinite(top)) {
            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vRight = vLeft + SystemParameters.VirtualScreenWidth;
            double vBottom = vTop + SystemParameters.VirtualScreenHeight;

            if (left >= vLeft - 40 && left <= vRight - 80 && top >= vTop - 20 && top <= vBottom - 80) {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (_agentState.IsMaximized) {
            WindowState = WindowState.Maximized;
        }

        App.ApplyTheme(_isDarkTheme, _viewModel.IsAiModeEnabled);

        _suppressUiEvents = true;
        DarkThemeToggleButton.IsChecked = _isDarkTheme;
        _suppressUiEvents = false;
    }

    private void SavePreferences() {
        _agentState.IsDarkTheme = _isDarkTheme;
        _agentState.IsAutoSyncEnabled = _viewModel.IsAutoSyncEnabled;
        _agentState.PersonalizationStrength = _viewModel.PersonalizationStrength.ToString();
        _agentState.IsInstrumentalOnly = _viewModel.IsInstrumentalOnly;
        _agentState.IsAiModeEnabled = _viewModel.IsAiModeEnabled;
        _agentState.AiMusicStyle = _viewModel.SelectedAiStyle.Value.ToString();
        _agentState.AiPlaylistUrls = _viewModel.AiPlaylistUrls;
        _agentState.IsQueueExpanded = _viewModel.IsQueueExpanded;
        _agentState.IsAlwaysOnTop = _viewModel.IsAlwaysOnTop;
        _agentState.IsMaximized = WindowState == WindowState.Maximized;

        if (WindowState == WindowState.Normal) {
            _agentState.WindowLeft = Left;
            _agentState.WindowTop = Top;
            _agentState.WindowWidth = Width;
            _agentState.WindowHeight = Height;
        }
        else {
            _agentState.WindowLeft = RestoreBounds.Left;
            _agentState.WindowTop = RestoreBounds.Top;
            _agentState.WindowWidth = RestoreBounds.Width;
            _agentState.WindowHeight = RestoreBounds.Height;
        }

        _stateService.Save(_agentState);
    }

    private void DarkThemeToggleButton_Click(object sender, RoutedEventArgs e) {
        if (_suppressUiEvents) {
            return;
        }

        _isDarkTheme = DarkThemeToggleButton.IsChecked == true;
        App.ApplyTheme(_isDarkTheme, _viewModel.IsAiModeEnabled);
    }

    private void OverdriveButton_Click(object sender, RoutedEventArgs e) {
        ToggleOverdrive(OverdriveButton);
    }

    private void SettingsOverdriveToggle_Click(object sender, RoutedEventArgs e) {
        ToggleOverdrive(SettingsOverdriveToggle);
    }

    private void ToggleOverdrive(FrameworkElement sourceControl) {
        Point origin = sourceControl.TranslatePoint(
            new Point(sourceControl.ActualWidth / 2.0, sourceControl.ActualHeight / 2.0),
            OverdriveFxCanvas);

        bool turningOn = !_viewModel.IsAiModeEnabled;
        _viewModel.IsAiModeEnabled = turningOn;

        if (turningOn) {
            _overdriveFx.PlayEngageExplosion(origin, () => App.ApplyTheme(_isDarkTheme, isOverdrive: true));
            _viewModel.TriggerRescoreIfEnvironmentReady();
        }
        else {
            _overdriveFx.PlayPowerDownPulse(origin, () => App.ApplyTheme(_isDarkTheme, isOverdrive: false));
        }
    }

    private void OnChatMessageAdded() {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
            if (ChatScrollViewer.Visibility == Visibility.Visible) {
                ChatScrollViewer.ScrollToEnd();
            }
        });
    }

    private void AgentTab_Changed(object sender, RoutedEventArgs e) {
        if (ChatScrollViewer is null || LogsTextBox is null) {
            return;
        }

        bool showChat = ChatTabRadio.IsChecked == true;
        ChatScrollViewer.Visibility = showChat ? Visibility.Visible : Visibility.Collapsed;
        LogsTextBox.Visibility = showChat ? Visibility.Collapsed : Visibility.Visible;

        if (showChat) {
            ChatScrollViewer.ScrollToEnd();
        }
        else {
            LogsTextBox.ScrollToEnd();
        }
    }

    private void LogsTextBox_TextChanged(object sender, TextChangedEventArgs e) {
        LogsTextBox.ScrollToEnd();
    }

    private void MarkdownHost_Loaded(object sender, RoutedEventArgs e) {
        if (sender is Panel panel) {
            MarkdownRenderer.RenderInto(panel, panel.Tag as string);
        }
    }

    private void MarkdownHost_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) {
        if (sender is Panel panel) {
            MarkdownRenderer.RenderInto(panel, panel.Tag as string);
        }
    }

    private void CopyChatMessageMenuItem_Click(object sender, RoutedEventArgs e) {
        if (sender is MenuItem { Tag: string text } && !string.IsNullOrEmpty(text)) {
            try {
                Clipboard.SetText(text);
            }
            catch {
                // Clipboard can briefly be locked by another application on Windows.
            }
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e) {
        _overdriveFx.Stop();
        _viewModel.ChatMessageAdded -= OnChatMessageAdded;
        _viewModel.Shutdown();
        SavePreferences();
    }
}
