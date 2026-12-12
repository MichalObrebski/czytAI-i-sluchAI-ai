using System.IO;
using System.Net.Http;
using System.Windows;
using czytAI_i_sluchAI_ai.Agents;
using czytAI_i_sluchAI_ai.Agents.ModelClients;
using czytAI_i_sluchAI_ai.Agents.Prompts;
using czytAI_i_sluchAI_ai.Agents.Tools;
using czytAI_i_sluchAI_ai.Infrastructure.Configuration;
using czytAI_i_sluchAI_ai.Infrastructure.Logging;
using czytAI_i_sluchAI_ai.Mcp;
using czytAI_i_sluchAI_ai.MVVM.Models;
using czytAI_i_sluchAI_ai.MVVM.ViewModels;
using czytAI_i_sluchAI_ai.MVVM.Views;
using czytAI_i_sluchAI_ai.Services.LocalCatalog;
using czytAI_i_sluchAI_ai.Services.ScreenText;
using czytAI_i_sluchAI_ai.Services.Spotify;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace czytAI_i_sluchAI_ai;

/// <summary>
/// Application entry point and composition root: the only place that names concrete classes.
/// Everything is registered in a dependency injection container, and every class receives
/// what it needs through its constructor.
/// </summary>
/// <remarks>
/// The app starts in one of two modes that share the same services and tools:
/// the window (default), or an MCP server over stdio when started with <see cref="McpServerSwitch"/>.
/// </remarks>
public partial class App : Application
{
    /// <summary>
    /// Command-line switch that starts the app as an MCP server instead of the window, e.g.
    /// <c>czytAI-i-sluchAI-ai.exe --mcp</c> as the command in an MCP client's configuration.
    /// </summary>
    public const string McpServerSwitch = "--mcp";

    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Keys must be loaded before any registration below reads the environment variables.
        SecretsLoader.Load();

        if (e.Args.Contains(McpServerSwitch, StringComparer.OrdinalIgnoreCase))
        {
            // Before anything touches Console, which keeps the streams it opens first.
            bool inTerminal = ConsoleAttacher.AttachToParentConsoleIfNeeded();

            // The server runs on the thread pool, away from the UI thread, which has nothing
            // to do in this mode but keep the process alive until Shutdown.
            _ = Task.Run(() => RunMcpServerAsync(inTerminal));
            return;
        }

        _services = ConfigureWindowServices().BuildServiceProvider();

        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        _ = _services.GetRequiredService<MainViewModel>().InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Disposes what the container created, such as the loggers and the HttpClient.
        _services?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Services of the window mode: the shared ones plus the agent, the window and its log.</summary>
    private static ServiceCollection ConfigureWindowServices()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);

        // ── Model and API: change these lines to switch what runs the agent ─────────────────
        // The model names themselves are in the agent class (CloudAgent.Models / LocalAgent.Model).
        // Only the window has an agent; over MCP, the client's own model calls the tools.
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

        services.AddSingleton<ISystemPromptProvider, SystemPromptProvider>();

        // Conversation shown in the window; log lines go there too.
        var conversationLog = new ConversationLog(true);
        services.AddSingleton(conversationLog);
        services.AddLogging(builder => builder.AddProvider(new CallbackLoggerProvider(line => conversationLog.AppendLine(line))));

        services.AddSingleton(sp => new MainViewModel(
            sp.GetRequiredService<ConversationLog>(),
            sp.GetRequiredService<IScreenTextReader>(),
            cancellationToken => CreateAgentAsync(sp, cancellationToken)));
        services.AddSingleton<MainWindow>();

        return services;
    }

    /// <summary>
    /// Runs the MCP server until the client disconnects, then exits. No window is shown.
    /// Over stdio, standard output carries the protocol, so log lines go to standard error.
    /// </summary>
    /// <param name="inTerminal">Started from a terminal rather than by an MCP client.</param>
    private async Task RunMcpServerAsync(bool inTerminal)
    {
        int exitCode = 0;
        try
        {
            if (inTerminal)
            {
                Console.Error.WriteLine(
                    "MCP server on stdio: send one JSON-RPC message per line on standard input. Ctrl+C stops it.");
            }

            var builder = Host.CreateEmptyApplicationBuilder(settings: null);
            ConfigureServices(builder.Services);
            builder.Logging.AddProvider(new CallbackLoggerProvider(line => Console.Error.WriteLine(line)));

            // Only MCP clients may let the model read the screen by itself; they also get the
            // screen_text prompt, which hands the text over when the user picks it.
            builder.Services.AddSingleton<IAgentTool, ReadScreenTextTool>();

            // ── MCP server: the transport is chosen here; the tools are all IAgentTool registrations.
            // For HTTP instead of stdio, use the ModelContextProtocol.AspNetCore package and WithHttpTransport().
            builder.Services
                .AddMcpServer()
                .WithStdioServerTransport()
                .WithAgentTools()
                .WithPrompts<ScreenTextMcpPrompt>();

            using var host = builder.Build();
            await host.RunAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] MCP server stopped: {ex}");
            exitCode = 1;
        }

        // Shutdown belongs to the UI thread; this method runs on the thread pool.
        await Dispatcher.InvokeAsync(() => Shutdown(exitCode));
    }

    /// <summary>Services shared by both modes: Spotify, the catalog and the tools.</summary>
    private static void ConfigureServices(IServiceCollection services)
    {
        // ── Spotify playback: keep one of the two options ───────────────────────────────────
        // The token provider is created on first use (Deferred…), so missing keys fail only the
        // Spotify calls, not the tools that do not use Spotify.
        //
        // A) Open the track on this computer (desktop app, or web player in the browser).
        //    No user sign-in and no Premium needed; uses SPOTIFY_CLIENT_ID and SPOTIFY_CLIENT_SECRET.
        services.AddSingleton<ISpotifyAccessTokenProvider>(sp => new DeferredSpotifyAccessTokenProvider(
            () => new SpotifyClientCredentialsTokenProvider(
                RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file."),
                RequireEnvironmentVariable("SPOTIFY_CLIENT_SECRET", "Add it to the .env file."),
                sp.GetRequiredService<HttpClient>())));
        services.AddSingleton<ISpotifyPlayer, SpotifyLinkPlayer>();
        //
        // B) Play on the user's Spotify device (phone, speaker, desktop app) through the Web API.
        //    Needs a one-time browser sign-in and a Premium account; uses SPOTIFY_CLIENT_ID and
        //    the optional SPOTIFY_REDIRECT_URI and SPOTIFY_DEVICE_ID. Replace the two registrations above with:
        // services.AddSingleton<ISpotifyAccessTokenProvider>(sp => new DeferredSpotifyAccessTokenProvider(
        //     () => new SpotifyUserAuthenticator(
        //         sp.GetRequiredService<HttpClient>(),
        //         RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file."),
        //         Environment.GetEnvironmentVariable("SPOTIFY_REDIRECT_URI"),
        //         logger: sp.GetRequiredService<ILogger<SpotifyUserAuthenticator>>())));
        // services.AddSingleton<ISpotifyPlayer>(sp => new SpotifyConnectPlayer(
        //     sp.GetRequiredService<SpotifyWebApiClient>(),
        //     Environment.GetEnvironmentVariable("SPOTIFY_DEVICE_ID"),
        //     sp.GetRequiredService<ILogger<SpotifyConnectPlayer>>()));
        // ─────────────────────────────────────────────────────────────────────────────────────

        services.AddSingleton<SpotifyWebApiClient>();
        services.AddSingleton<RecentTrackHistory>(sp => new RecentTrackHistory(logger: sp.GetRequiredService<ILogger<RecentTrackHistory>>()));

        // Screen text extraction (OCR). The window sends its result in the user's message;
        // the MCP server hands it over as a prompt and through the read_screen_text tool.
        services.AddSingleton<IScreenTextReader, TesseractScreenTextReader>();

        // Tools the model may call; the MCP server exposes the same ones, plus read_screen_text.
        // Adding a tool means registering it here.
        services.AddSingleton<IAgentTool, SearchSpotifyTool>();
        services.AddSingleton<IAgentTool, PlaySpotifySongTool>();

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

        return services.GetRequiredService<Agent>();
    }

    private static string RequireEnvironmentVariable(string name, string hint)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"{name} is missing. {hint}")
            : value;
    }
}
