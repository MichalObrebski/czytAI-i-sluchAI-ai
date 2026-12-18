using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;

using CzytAI.AgentApp.Configuration;
using CzytAI.AgentApp.Logging;
using CzytAI.AgentApp.Models;
using CzytAI.AgentApp.Services;
using CzytAI.AgentApp.ViewModels;
using CzytAI.AgentApp.Views;
using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Music;
using CzytAI.Core.Agents;
using CzytAI.Core.Agents.ModelClients;
using CzytAI.Core.Agents.Prompts;
using CzytAI.Core.Agents.Tools;
using CzytAI.Core.Coordination;
using CzytAI.Core.Ipc;
using CzytAI.Core.LocalCatalog;
using CzytAI.Core.Music;
using CzytAI.Music.Spotify;
using CzytAI.Ui.Shared.Native;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CzytAI.AgentApp;

/// <summary>
/// Application entry point and composition root for the standalone AI Soundtrack Companion app.
/// Startup-only configuration for LLM backend, music provider, and localhost WebSocket IPC host.
/// </summary>
public partial class App : Application {
    private ServiceProvider? _services;

    public static bool IsDarkTheme { get; private set; }

    public static bool IsOverdriveTheme { get; private set; }

    public static void ApplyTheme(bool isDark, bool isOverdrive = false) {
        IsOverdriveTheme = isOverdrive;
        IsDarkTheme = isOverdrive || isDark;
        if (Current is null) {
            return;
        }

        var merged = Current.Resources.MergedDictionaries;
        if (merged.Count == 0) {
            return;
        }

        string uri = isOverdrive
            ? "pack://application:,,,/CzytAI.Ui.Shared;component/Themes/NeonOverdriveTheme.xaml"
            : (isDark
                ? "pack://application:,,,/CzytAI.Ui.Shared;component/Themes/DarkTheme.xaml"
                : "pack://application:,,,/CzytAI.Ui.Shared;component/Themes/LightTheme.xaml");
        merged[0] = new ResourceDictionary { Source = new Uri(uri, UriKind.Absolute) };

        foreach (Window window in Current.Windows) {
            WindowTitleBarHelper.ApplyDarkTitleBar(window, IsDarkTheme);
        }
    }

    protected override void OnStartup(StartupEventArgs e) {
        base.OnStartup(e);

        // Keys and optional settings must be loaded before any DI registration below reads them.
        SecretsLoader.Load();

        try {
            _services = ConfigureServices().BuildServiceProvider();

            var window = _services.GetRequiredService<AgentWindow>();
            MainWindow = window;
            window.Show();

            _ = _services.GetRequiredService<MainViewModel>().InitializeAsync();
        }
        catch (Exception ex) {
            MessageBox.Show(
                $"Startup error:\n\n{ex.Message}",
                "czytAI & słuchAI — Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e) {
        // Disposes RemoteEnvironmentHost, PlaybackFeedbackMonitor, SoundtrackCoordinator, HttpClient, and loggers.
        _services?.Dispose();
        base.OnExit(e);
    }

    private static ServiceCollection ConfigureServices() {
        var services = new ServiceCollection();

        // One HttpClient for all APIs (registered before music provider so TryAddSingleton keeps the 5m timeout).
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromMinutes(5) });

        // ── Model and API: change these lines to switch what runs the agent ─────────────────
        // Cloud model through the Gemini API:
        services.AddSingleton<IChatModelClient>(sp => new GeminiChatModelClient(
            RequireEnvironmentVariable("GEMINI_API_KEY", "Get a key at https://aistudio.google.com/apikey and add it to .env (in src/CzytAI.AgentApp/.env or repo root)."),
            sp.GetRequiredService<HttpClient>()));
        // Deferred so missing GEMINI_API_KEY does not crash AgentWindow construction before InitializeAsync can display the error.
        services.AddSingleton<ITextSummarizer>(sp => new DeferredTextSummarizer(
            () => new CloudModelTextSummarizer(
                sp.GetRequiredService<IChatModelClient>(),
                logger: sp.GetService<ILogger<CloudModelTextSummarizer>>())));
        services.AddSingleton<Agent>(sp => new CloudAgent(
            sp.GetRequiredService<IChatModelClient>(),
            sp.GetServices<IAgentTool>(),
            sp.GetRequiredService<ISoundtrackEnvironment>(),
            sp.GetRequiredService<ISystemPromptProvider>(),
            sp.GetRequiredService<ILogger<CloudAgent>>()));
        //
        // Local model in Ollama (no IChatModelClient needed) — replace the registrations above with:
        // services.AddSingleton<Agent>(sp => new LocalAgent(
        //     sp.GetServices<IAgentTool>(),
        //     sp.GetRequiredService<ISoundtrackEnvironment>(),
        //     sp.GetRequiredService<ISystemPromptProvider>(),
        //     sp.GetRequiredService<HttpClient>()));
        //
        // Any Microsoft.Extensions.AI client (OpenAI, Azure, ...) — register it as IChatModelClient:
        // services.AddSingleton<IChatModelClient>(_ => new MicrosoftAIChatModelClient(<IChatClient>, "<provider name>"));
        // ─────────────────────────────────────────────────────────────────────────────────────

        // ── Music provider: keep one of the startup options ─────────────────────────────────
        // A) Open the track on this computer (desktop app or web player). No user sign-in or Premium needed:
        // services.AddSpotifyLink(
        //     RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file."),
        //     RequireEnvironmentVariable("SPOTIFY_CLIENT_SECRET", "Add it to the .env file."));
        //
        // B) Play on the user's Spotify Connect device through the Web API (PKCE OAuth):
        services.AddSpotifyConnect(
            RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file."),
            Environment.GetEnvironmentVariable("SPOTIFY_REDIRECT_URI"),
            Environment.GetEnvironmentVariable("SPOTIFY_DEVICE_ID"));
        // ─────────────────────────────────────────────────────────────────────────────────────

        // External environment IPC host (localhost WebSocket JSON-RPC 2.0 on AGENT_IPC_PORT / 17420).
        services.AddSingleton<RemoteEnvironmentHost>();
        services.AddSingleton<ISoundtrackEnvironment>(sp => sp.GetRequiredService<RemoteEnvironmentHost>());

        // Core domain services.
        services.AddSingleton(sp => new RecentTrackHistory(logger: sp.GetRequiredService<ILogger<RecentTrackHistory>>()));
        services.AddSingleton<SoundtrackQueue>();

        PersonalizationStrength configuredTasteStrength = UserTasteProfileService.ParseStrength(
            Environment.GetEnvironmentVariable("PERSONALIZATION_STRENGTH"),
            PersonalizationStrength.Balanced);
        bool configuredInstrumentalOnly = IsTruthyEnv(Environment.GetEnvironmentVariable("INSTRUMENTAL_ONLY"));
        services.AddSingleton(sp => new UserTasteProfileService(
            sp.GetService<IUserListeningHistorySource>(),
            sp.GetService<LocalTrackCatalog>(),
            sp.GetService<ITextSummarizer>(),
            logger: sp.GetRequiredService<ILogger<UserTasteProfileService>>(),
            initialStrength: configuredTasteStrength,
            initialInstrumentalOnly: configuredInstrumentalOnly));

        bool configuredAiMode = IsTruthyEnv(Environment.GetEnvironmentVariable("AI_MODE"));
        AiMusicStyle configuredAiStyle = AiMusicCatalogService.ParseStyle(
            Environment.GetEnvironmentVariable("AI_MODE_STYLE"),
            AiMusicStyle.Any);
        string? configuredAiPlaylists = Environment.GetEnvironmentVariable("AI_MODE_PLAYLISTS");
        services.AddSingleton(sp => new AiMusicCatalogService(
            sp.GetRequiredService<IMusicCatalog>(),
            sp.GetService<IPlaylistSource>(),
            logger: sp.GetRequiredService<ILogger<AiMusicCatalogService>>(),
            initialEnabled: configuredAiMode,
            initialStyle: configuredAiStyle,
            initialPlaylistsRaw: configuredAiPlaylists));

        services.AddSingleton(sp => new PlaybackFeedbackMonitor(
            sp.GetService<IPlaybackStateReader>(),
            sp.GetRequiredService<SoundtrackQueue>(),
            sp.GetRequiredService<UserTasteProfileService>(),
            sp.GetRequiredService<ILogger<PlaybackFeedbackMonitor>>()));

        services.AddSingleton<ISystemPromptProvider>(sp => new SystemPromptProvider(
            sp.GetRequiredService<RecentTrackHistory>(),
            sp.GetRequiredService<SoundtrackQueue>(),
            sp.GetRequiredService<UserTasteProfileService>(),
            sp.GetService<AiMusicCatalogService>(),
            sp.GetService<ISoundtrackEnvironment>(),
            sp.GetService<IMusicProvider>()));

        services.AddSingleton<SoundtrackCoordinator>();

        // Universal music tools (remote environment tools are resolved dynamically per SendAsync call).
        services.AddSingleton<IAgentTool, SearchMusicTool>();
        services.AddSingleton<IAgentTool, SearchAiCatalogTool>();
        services.AddSingleton<IAgentTool, StartSoundtrackQueueTool>();
        services.AddSingleton<IAgentTool, PlayTrackTool>();
        services.AddSingleton<IAgentTool, QueueTrackTool>();

        if (File.Exists(LocalTrackCatalog.DefaultDatabasePath)) {
            services.AddSingleton(sp => LocalTrackCatalog.Open(
                LocalTrackCatalog.DefaultDatabasePath,
                sp.GetRequiredService<ILogger<LocalTrackCatalog>>()));
            services.AddSingleton<IAgentTool, SearchLocalCatalogTool>();
        }

        // Conversation log and logging pipeline.
        var conversationLog = new ConversationLog();
        services.AddSingleton(conversationLog);
        services.AddLogging(builder => builder.AddProvider(new CallbackLoggerProvider(line => conversationLog.AppendLine(line))));

        // Companion state, ViewModel, and Window.
        services.AddSingleton<AgentStateService>();
        services.AddSingleton(sp => sp.GetRequiredService<AgentStateService>().Load());
        services.AddSingleton(sp => new MainViewModel(
            sp.GetRequiredService<ConversationLog>(),
            sp.GetRequiredService<SoundtrackQueue>(),
            sp.GetRequiredService<ISoundtrackEnvironment>(),
            sp.GetRequiredService<SoundtrackCoordinator>(),
            sp.GetRequiredService<IMusicProvider>(),
            sp.GetRequiredService<IMusicPlayer>(),
            sp.GetRequiredService<UserTasteProfileService>(),
            sp.GetRequiredService<AiMusicCatalogService>(),
            cancellationToken => CreateAgentAsync(sp, cancellationToken),
            sp.GetRequiredService<PlaybackFeedbackMonitor>()));
        services.AddSingleton<AgentWindow>();

        return services;
    }

    /// <summary>
    /// Starts the environment IPC listener, initializes the active music provider, opens the local
    /// catalog off the UI thread, and creates the agent.
    /// </summary>
    private static async Task<Agent> CreateAgentAsync(IServiceProvider services, CancellationToken cancellationToken) {
        var envHost = services.GetRequiredService<RemoteEnvironmentHost>();
        try {
            envHost.Start();
        }
        catch (SocketException ex) {
            string message = $"Could not start environment IPC listener on {envHost.EndpointUri}: {ex.Message}. Standalone chat remains available.";
            services.GetRequiredService<ILogger<App>>().LogError(ex, "Environment IPC host failed to start on {Endpoint}.", envHost.EndpointUri);
            services.GetRequiredService<MainViewModel>().ShowSystemError(message);
        }

        await services.GetRequiredService<IMusicProvider>().InitializeAsync(cancellationToken);

        Agent agent = services.GetRequiredService<Agent>();

        LocalTrackCatalog? catalog = await Task.Run(() => services.GetService<LocalTrackCatalog>(), cancellationToken);
        if (catalog is null) {
            services.GetRequiredService<ILogger<App>>().LogWarning(
                "Local catalog not found at {Path}; the search_local_catalog tool is disabled.",
                LocalTrackCatalog.DefaultDatabasePath);
        }

        _ = services.GetRequiredService<UserTasteProfileService>().RefreshIfStaleAsync(CancellationToken.None);
        services.GetRequiredService<PlaybackFeedbackMonitor>().Start();

        return agent;
    }

    private static bool IsTruthyEnv(string? value) =>
        value is not null
        && (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value == "1"
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static string RequireEnvironmentVariable(string name, string hint) {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"{name} is missing. {hint}")
            : value;
    }

    private sealed class DeferredTextSummarizer(Func<ITextSummarizer> factory) : ITextSummarizer {
        private readonly Lazy<ITextSummarizer> _inner = new(factory);

        public Task<string?> SummarizeAsync(string systemInstruction, string userText, CancellationToken cancellationToken) =>
            _inner.Value.SummarizeAsync(systemInstruction, userText, cancellationToken);
    }
}
