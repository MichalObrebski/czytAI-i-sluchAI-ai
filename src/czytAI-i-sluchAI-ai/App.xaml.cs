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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Keys must be loaded before any registration below reads the environment variables.
        SecretsLoader.Load();

        _services = ConfigureServices().BuildServiceProvider();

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

    private static ServiceCollection ConfigureServices()
    {
        var services = new ServiceCollection();

        // ── Model and API: change these lines to switch what runs the agent ─────────────────
        // The model name itself is a constant in the agent class (CloudAgent.Model / LocalAgent.Model).
        //
        // Cloud model through the Gemini API:
        services.AddSingleton<IChatModelClient>(sp => new GeminiChatModelClient(
            RequireEnvironmentVariable("GEMINI_API_KEY", "Get a key at https://aistudio.google.com/apikey."),
            sp.GetRequiredService<HttpClient>()));
        services.AddSingleton<Agent>(sp => new CloudAgent(
            sp.GetRequiredService<IChatModelClient>(),
            sp.GetServices<IAgentTool>(),
            AgentPrompts.LoadSystemPrompt()));
        //
        // Local model in Ollama (no IChatModelClient needed) — replace the two registrations above with:
        // services.AddSingleton<Agent>(sp => new LocalAgent(
        //     sp.GetServices<IAgentTool>(), AgentPrompts.LoadSystemPrompt(), sp.GetRequiredService<HttpClient>()));
        //
        // Any Microsoft.Extensions.AI client (OpenAI, Azure, …) — register it as the IChatModelClient:
        // services.AddSingleton<IChatModelClient>(_ => new MicrosoftAIChatModelClient(<IChatClient>, "<provider name>"));
        // ─────────────────────────────────────────────────────────────────────────────────────

        // Tools the model may call. Adding a tool means registering it here.
        services.AddSingleton<IAgentTool, SearchSpotifyTool>();
        services.AddSingleton<IAgentTool, PlaySpotifySongTool>();
        services.AddSingleton<IAgentTool, ReadScreenTextTool>();

        // Spotify.
        services.AddSingleton<ISpotifyAccessTokenProvider>(sp => new SpotifyClientCredentialsTokenProvider(
            RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file."),
            RequireEnvironmentVariable("SPOTIFY_CLIENT_SECRET", "Add it to the .env file."),
            sp.GetRequiredService<HttpClient>()));
        services.AddSingleton<SpotifyCatalog>();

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
            cancellationToken => CreateAgentAsync(sp, cancellationToken)));
        services.AddSingleton<MainWindow>();

        return services;
    }

    /// <summary>
    /// Creates the agent for the view model. Any exception (such as a missing key) is shown
    /// in the window by the view model.
    /// </summary>
    private static async Task<Agent> CreateAgentAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // The first Spotify token is requested right away, so wrong credentials are reported
        // at startup rather than on the first command.
        await services.GetRequiredService<ISpotifyAccessTokenProvider>().GetAccessTokenAsync(cancellationToken);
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
