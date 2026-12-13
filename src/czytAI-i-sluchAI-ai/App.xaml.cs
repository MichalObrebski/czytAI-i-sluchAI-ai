using System.IO;
using System.Net.Http;
using System.Windows;
using czytAI_i_sluchAI_ai.Agents;
using czytAI_i_sluchAI_ai.Agents.ModelClients;
using czytAI_i_sluchAI_ai.Agents.Prompts;
using czytAI_i_sluchAI_ai.Agents.Tools;
using czytAI_i_sluchAI_ai.Infrastructure.Configuration;
using czytAI_i_sluchAI_ai.Infrastructure.Logging;
using czytAI_i_sluchAI_ai.MVVM.Models;
using czytAI_i_sluchAI_ai.MVVM.ViewModels;
using czytAI_i_sluchAI_ai.MVVM.Views;
using czytAI_i_sluchAI_ai.PdfReader.Native;
using czytAI_i_sluchAI_ai.PdfReader.Services;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using czytAI_i_sluchAI_ai.Services.Spotify;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace czytAI_i_sluchAI_ai;

/// <summary>
/// Application entry point and composition root: the only place that names concrete classes.
/// Everything is registered in a dependency injection container, and every class receives
/// what it needs through its constructor.
/// </summary>
public partial class App : Application
{
    private ServiceProvider? _services;

    public static bool IsDarkTheme { get; private set; }

    public static bool IsOverdriveTheme { get; private set; }

    public static void ApplyTheme(bool isDark, bool isOverdrive = false)
    {
        IsOverdriveTheme = isOverdrive;
        IsDarkTheme = isOverdrive || isDark;
        if (Current is null)
        {
            return;
        }

        var merged = Current.Resources.MergedDictionaries;
        if (merged.Count == 0)
        {
            return;
        }

        string uri = isOverdrive
            ? "PdfReader/Themes/NeonOverdriveTheme.xaml"
            : (isDark ? "PdfReader/Themes/DarkTheme.xaml" : "PdfReader/Themes/LightTheme.xaml");
        merged[0] = new ResourceDictionary { Source = new Uri(uri, UriKind.Relative) };

        foreach (Window window in Current.Windows)
        {
            WindowTitleBarHelper.ApplyDarkTitleBar(window, IsDarkTheme);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Keys and optional settings must be loaded before any registration below reads them.
        SecretsLoader.Load();

        _services = ConfigureServices().BuildServiceProvider();

        var window = _services.GetRequiredService<MainWindow>();
        string? initialPdfPath = e.Args.FirstOrDefault(File.Exists);
        window.SetInitialPdfPath(initialPdfPath);
        MainWindow = window;
        window.Show();

        _ = _services.GetRequiredService<MainViewModel>().InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Disposes what the container created, such as loggers, HttpClient, coordinator, and PDFium handle.
        _services?.Dispose();
        base.OnExit(e);
    }

    private static ServiceCollection ConfigureServices()
    {
        var services = new ServiceCollection();

        // ── Model and API: change these lines to switch what runs the agent ─────────────────
        // The model names themselves are in the agent class (CloudAgent.Models / LocalAgent.Model).
        //
        // Cloud model through the Gemini API:
        services.AddSingleton<IChatModelClient>(sp => new GeminiChatModelClient(
            RequireEnvironmentVariable("GEMINI_API_KEY", "Get a key at https://aistudio.google.com/apikey."),
            sp.GetRequiredService<HttpClient>()));
        services.AddSingleton<Agent>(sp => new CloudAgent(
            sp.GetRequiredService<IChatModelClient>(),
            sp.GetServices<IAgentTool>(),
            sp.GetRequiredService<ISystemPromptProvider>(),
            sp.GetRequiredService<ILogger<CloudAgent>>()));
        //
        // Local model in Ollama (no IChatModelClient needed) — replace the two registrations above with:
        // services.AddSingleton<Agent>(sp => new LocalAgent(
        //     sp.GetServices<IAgentTool>(), sp.GetRequiredService<ISystemPromptProvider>(), sp.GetRequiredService<HttpClient>()));
        //
        // Any Microsoft.Extensions.AI client (OpenAI, Azure, …) — register it as the IChatModelClient:
        // services.AddSingleton<IChatModelClient>(_ => new MicrosoftAIChatModelClient(<IChatClient>, "<provider name>"));
        // ─────────────────────────────────────────────────────────────────────────────────────

        // ── Spotify playback: keep one of the two options ───────────────────────────────────
        // A) Open the track on this computer (desktop app, or web player in the browser).
        //    No user sign-in and no Premium needed; uses SPOTIFY_CLIENT_ID and SPOTIFY_CLIENT_SECRET.
        // services.AddSingleton<ISpotifyAccessTokenProvider>(sp => new SpotifyClientCredentialsTokenProvider(
        //     RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file."),
        //     RequireEnvironmentVariable("SPOTIFY_CLIENT_SECRET", "Add it to the .env file."),
        //     sp.GetRequiredService<HttpClient>()));
        // services.AddSingleton<ISpotifyPlayer, SpotifyLinkPlayer>();
        //
        // B) Play on the user's Spotify device (phone, speaker, desktop app) through the Web API.
        //    Needs a one-time browser sign-in and a Premium account; uses SPOTIFY_CLIENT_ID and
        //    the optional SPOTIFY_REDIRECT_URI and SPOTIFY_DEVICE_ID.
        services.AddSingleton<ISpotifyAccessTokenProvider>(sp => new SpotifyUserAuthenticator(
            sp.GetRequiredService<HttpClient>(),
            RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file."),
            Environment.GetEnvironmentVariable("SPOTIFY_REDIRECT_URI"),
            logger: sp.GetRequiredService<ILogger<SpotifyUserAuthenticator>>()));
        services.AddSingleton<ISpotifyPlayer>(sp => new SpotifyConnectPlayer(
            sp.GetRequiredService<SpotifyWebApiClient>(),
            Environment.GetEnvironmentVariable("SPOTIFY_DEVICE_ID"),
            sp.GetRequiredService<ILogger<SpotifyConnectPlayer>>()));
        // ─────────────────────────────────────────────────────────────────────────────────────

        services.AddSingleton<SpotifyWebApiClient>();
        services.AddSingleton<RecentTrackHistory>(sp => new RecentTrackHistory(logger: sp.GetRequiredService<ILogger<RecentTrackHistory>>()));
        services.AddSingleton<SoundtrackQueue>();
        var configuredTasteStrength = UserTasteProfileService.ParseStrength(
            Environment.GetEnvironmentVariable("PERSONALIZATION_STRENGTH"),
            PersonalizationStrength.Balanced);
        bool configuredInstrumentalOnly = IsTruthyEnv(Environment.GetEnvironmentVariable("INSTRUMENTAL_ONLY"));
        services.AddSingleton(sp => new UserTasteProfileService(
            sp.GetRequiredService<SpotifyWebApiClient>(),
            sp.GetService<LocalTrackCatalog>(),
            sp.GetService<IChatModelClient>(),
            logger: sp.GetRequiredService<ILogger<UserTasteProfileService>>(),
            initialStrength: configuredTasteStrength,
            initialInstrumentalOnly: configuredInstrumentalOnly));

        bool configuredAiMode = IsTruthyEnv(Environment.GetEnvironmentVariable("AI_MODE"));
        var configuredAiStyle = AiMusicCatalogService.ParseStyle(
            Environment.GetEnvironmentVariable("AI_MODE_STYLE"),
            AiMusicStyle.Any);
        string? configuredAiPlaylists = Environment.GetEnvironmentVariable("AI_MODE_PLAYLISTS");
        services.AddSingleton(sp => new AiMusicCatalogService(
            sp.GetRequiredService<SpotifyWebApiClient>(),
            logger: sp.GetRequiredService<ILogger<AiMusicCatalogService>>(),
            initialEnabled: configuredAiMode,
            initialStyle: configuredAiStyle,
            initialPlaylistsRaw: configuredAiPlaylists));

        services.AddSingleton<PlaybackFeedbackMonitor>();
        services.AddSingleton<ISystemPromptProvider, SystemPromptProvider>();

        // Built-in PDF reader services & lookahead reading coordinator.
        int? configuredWindowSize = int.TryParse(Environment.GetEnvironmentVariable("PDF_PAGE_WINDOW_SIZE"), out int parsedWindowSize)
            ? parsedWindowSize
            : null;
        services.AddSingleton<PdfDocumentService>();
        services.AddSingleton(sp => new PdfReadingContext(sp.GetRequiredService<PdfDocumentService>(), configuredWindowSize));
        services.AddSingleton<ReadingSoundtrackCoordinator>();

        // Tools the model may call. Adding a tool means registering it here.
        services.AddSingleton<IAgentTool, SearchSpotifyTool>();
        services.AddSingleton<IAgentTool, SearchAiCatalogTool>();
        services.AddSingleton<IAgentTool, StartSoundtrackQueueTool>();
        services.AddSingleton<IAgentTool, PlaySpotifySongTool>();
        services.AddSingleton<IAgentTool, QueueSpotifySongTool>();
        services.AddSingleton<IAgentTool, ReadPdfPagesTool>();

        // The local catalog (RAG) is optional: without the database the app runs without the
        // search_local_catalog tool.
        if (File.Exists(LocalTrackCatalog.DefaultDatabasePath))
        {
            services.AddSingleton(sp => LocalTrackCatalog.Open(
                LocalTrackCatalog.DefaultDatabasePath,
                sp.GetRequiredService<ILogger<LocalTrackCatalog>>()));
            services.AddSingleton<IAgentTool, SearchLocalCatalogTool>();
        }

        // One HttpClient for all APIs. The long timeout leaves room for slow model answers,
        // especially from local models on modest hardware.
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromMinutes(5) });

        // Conversation shown in the window; log lines go there too.
        var conversationLog = new ConversationLog();
        services.AddSingleton(conversationLog);
        services.AddLogging(builder => builder.AddProvider(new CallbackLoggerProvider(line => conversationLog.AppendLine(line))));

        // Window.
        services.AddSingleton(sp => new MainViewModel(
            sp.GetRequiredService<ConversationLog>(),
            sp.GetRequiredService<SoundtrackQueue>(),
            sp.GetRequiredService<PdfReadingContext>(),
            sp.GetRequiredService<ReadingSoundtrackCoordinator>(),
            sp.GetRequiredService<UserTasteProfileService>(),
            sp.GetRequiredService<AiMusicCatalogService>(),
            cancellationToken => CreateAgentAsync(sp, cancellationToken),
            sp.GetRequiredService<PlaybackFeedbackMonitor>()));
        services.AddSingleton<MainWindow>();

        return services;
    }

    /// <summary>
    /// Creates the agent for the view model. Any exception (such as a missing key) is shown
    /// in the window by the view model.
    /// </summary>
    private static async Task<Agent> CreateAgentAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // The first Spotify token is requested right away, so wrong credentials (or the
        // browser sign-in of option B) happen at startup rather than on the first command.
        await services.GetRequiredService<ISpotifyAccessTokenProvider>().GetAccessTokenAsync(cancellationToken);

        // Opening the catalog touches the disk, so it is done off the UI thread.
        var catalog = await Task.Run(() => services.GetService<LocalTrackCatalog>(), cancellationToken);
        if (catalog is null)
        {
            services.GetRequiredService<ILogger<App>>().LogWarning(
                "Local catalog not found at {Path}; the search_local_catalog tool is disabled.",
                LocalTrackCatalog.DefaultDatabasePath);
        }

        // Sync Spotify taste profile in the background (non-blocking) and start implicit feedback monitoring.
        _ = services.GetRequiredService<UserTasteProfileService>().RefreshIfStaleAsync(CancellationToken.None);
        services.GetRequiredService<PlaybackFeedbackMonitor>().Start();

        return services.GetRequiredService<Agent>();
    }

    private static bool IsTruthyEnv(string? value) =>
        value is not null
        && (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value == "1"
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static string RequireEnvironmentVariable(string name, string hint)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"{name} is missing. {hint}")
            : value;
    }
}
