using System.ComponentModel;
using System.Windows;
using czytAI_i_sluchAI_ai.PdfReader.Services;

namespace czytAI_i_sluchAI_ai.PdfReader.Views;

/// <summary>
/// Asks for the address of a PDF and downloads it into memory, showing progress.
/// On success <see cref="Result"/> holds the downloaded document.
/// </summary>
public partial class OpenUrlDialog : Window
{
    private CancellationTokenSource? _downloadCts;

    /// <param name="initialUrl">Address to fill in, e.g. a link dropped on the window.</param>
    /// <param name="startImmediately">Starts downloading right away, without waiting for Open.</param>
    public OpenUrlDialog(string? initialUrl = null, bool startImmediately = false)
    {
        InitializeComponent();
        PromptText.Text = $"Paste the address of a PDF file. It is read into memory, not saved to disk (up to {RemotePdfDownloader.MaxSizeBytes / (1024 * 1024)} MB).";
        UrlInput.Text = initialUrl ?? string.Empty;

        SourceInitialized += (_, _) => Native.WindowTitleBarHelper.ApplyDarkTitleBar(this, czytAI_i_sluchAI_ai.App.IsDarkTheme);
        Loaded += (_, _) =>
        {
            UrlInput.Focus();
            UrlInput.SelectAll();
            if (startImmediately && OpenButton.IsEnabled)
            {
                _ = DownloadAsync();
            }
        };
    }

    /// <summary>The downloaded PDF; set when the dialog closes with true.</summary>
    public RemotePdf? Result { get; private set; }

    private void UrlInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        OpenButton.IsEnabled = _downloadCts is null && RemotePdfDownloader.TryParseUrl(UrlInput.Text) is not null;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e) => _ = DownloadAsync();

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        // Cancels a running download; the dialog closes once it has stopped.
        _downloadCts?.Cancel();
        DialogResult = false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _downloadCts?.Cancel();
        base.OnClosing(e);
    }

    private async Task DownloadAsync()
    {
        if (_downloadCts is not null || RemotePdfDownloader.TryParseUrl(UrlInput.Text) is not { } url)
        {
            return;
        }

        using var cts = new CancellationTokenSource();
        _downloadCts = cts;
        SetDownloading(true);

        // Progress<T> reports on the UI thread, which created it.
        var progress = new Progress<DownloadProgress>(ShowProgress);
        try
        {
            Result = await RemotePdfDownloader.DownloadAsync(url, progress, cts.Token);
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the user; the dialog is already closing.
        }
        catch (RemotePdfException ex)
        {
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError($"Could not download the PDF: {ex.Message}");
        }
        finally
        {
            _downloadCts = null;
            if (IsLoaded)
            {
                SetDownloading(false);
            }
        }
    }

    private void SetDownloading(bool downloading)
    {
        UrlInput.IsReadOnly = downloading;
        OpenButton.IsEnabled = !downloading && RemotePdfDownloader.TryParseUrl(UrlInput.Text) is not null;
        ProgressPanel.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        if (downloading)
        {
            ErrorText.Visibility = Visibility.Collapsed;
            DownloadProgressBar.IsIndeterminate = true;
            ProgressText.Text = "Connecting...";
        }
    }

    private void ShowProgress(DownloadProgress p)
    {
        double receivedMb = p.BytesReceived / (1024.0 * 1024);
        if (p.TotalBytes is long total and > 0)
        {
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = Math.Min(1.0, (double)p.BytesReceived / total);
            ProgressText.Text = $"Downloading... {receivedMb:0.0} of {total / (1024.0 * 1024):0.0} MB";
        }
        else
        {
            ProgressText.Text = $"Downloading... {receivedMb:0.0} MB";
        }
    }

    private void ShowError(string message)
    {
        if (!IsLoaded)
        {
            return;
        }

        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
