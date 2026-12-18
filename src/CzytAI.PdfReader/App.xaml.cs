using System.IO;
using System.Windows;

using CzytAI.PdfReader.Ipc;
using CzytAI.PdfReader.Models;
using CzytAI.PdfReader.Services;
using CzytAI.PdfReader.Tools;
using CzytAI.PdfReader.Views;
using CzytAI.Ui.Shared.Native;

namespace CzytAI.PdfReader;

public partial class App : Application {
    private PdfDocumentService? _pdfService;
    private PdfReaderEnvironment? _environment;
    private WebSocketEnvironmentClient? _ipcClient;

    public static bool IsDarkTheme { get; private set; }

    public static void ApplyTheme(bool isDark) {
        IsDarkTheme = isDark;
        if (Current is null) {
            return;
        }

        var merged = Current.Resources.MergedDictionaries;
        if (merged.Count == 0) {
            return;
        }

        string uri = isDark
            ? "pack://application:,,,/CzytAI.Ui.Shared;component/Themes/DarkTheme.xaml"
            : "pack://application:,,,/CzytAI.Ui.Shared;component/Themes/LightTheme.xaml";
        merged[0] = new ResourceDictionary { Source = new Uri(uri, UriKind.Absolute) };

        foreach (Window window in Current.Windows) {
            WindowTitleBarHelper.ApplyDarkTitleBar(window, IsDarkTheme);
        }
    }

    protected override void OnStartup(StartupEventArgs e) {
        base.OnStartup(e);

        var stateService = new PdfReaderStateService();
        PdfReaderState state = stateService.Load();

        int? envWindowSize = int.TryParse(Environment.GetEnvironmentVariable("PDF_PAGE_WINDOW_SIZE"), out int parsedWindowSize)
            ? parsedWindowSize
            : null;
        int initialWindowSize = state.PageWindowSize ?? envWindowSize ?? PdfReadingContext.DefaultPageWindowSize;

        _pdfService = new PdfDocumentService();
        var readingContext = new PdfReadingContext(_pdfService, initialWindowSize);
        var readPagesTool = new ReadPdfPagesTool(readingContext);
        _environment = new PdfReaderEnvironment(readingContext, readPagesTool);
        _ipcClient = new WebSocketEnvironmentClient(_environment);

        var window = new PdfReaderWindow(_pdfService, readingContext, _ipcClient, stateService, state);
        string? initialPdfPath = e.Args.FirstOrDefault(File.Exists);
        window.SetInitialPdfPath(initialPdfPath);
        MainWindow = window;
        window.Show();

        _ipcClient.Start();
    }

    protected override void OnExit(ExitEventArgs e) {
        _ipcClient?.Dispose();
        _environment?.Dispose();
        _pdfService?.Dispose();
        base.OnExit(e);
    }
}
