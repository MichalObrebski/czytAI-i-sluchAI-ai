using System.Net.Http;
using System.Windows;
using czytAI_i_sluchAI_ai.Agents;
using czytAI_i_sluchAI_ai.Agents.ModelClients;
using czytAI_i_sluchAI_ai.Agents.Prompts;
using czytAI_i_sluchAI_ai.Agents.Tools;
using czytAI_i_sluchAI_ai.Infrastructure.Configuration;
using czytAI_i_sluchAI_ai.Infrastructure.Logging;
using czytAI_i_sluchAI_ai.MVVM.ViewModels;
using czytAI_i_sluchAI_ai.MVVM.Views;
using czytAI_i_sluchAI_ai.Services.Spotify;
using Microsoft.Extensions.Logging;

namespace czytAI_i_sluchAI_ai;

/// <summary>
/// Application entry point and the single place where the app's parts are created and
/// connected (composition root). Other classes receive what they need through their
/// constructors instead of creating it themselves.
/// </summary>
public partial class App : Application
{
    private ILoggerFactory? _loggerFactory;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Keys must be loaded before anything reads the environment variables.
        SecretsLoader.Load();

        MainViewModel? viewModel = null;

        // Log lines go to the conversation in the main window.
        _loggerFactory = LoggerFactory.Create(builder =>
            builder.AddProvider(new CallbackLoggerProvider(line => viewModel?.AppendLine(line))));

        var loggerFactory = _loggerFactory;
        viewModel = new MainViewModel(cancellationToken => CreateAgentAsync(loggerFactory, cancellationToken));

        var window = new MainWindow(viewModel);
        MainWindow = window;
        window.Show();

        _ = viewModel.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _loggerFactory?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// Builds the agent with its tools. Throws with a user-facing message when a required
    /// key is missing; the view model shows it in the conversation.
    /// </summary>
    private static async Task<Agent> CreateAgentAsync(ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var tools = await CreateToolsAsync(loggerFactory, cancellationToken);
        string systemPrompt = AgentPrompts.LoadSystemPrompt();

        // The only place that decides which model runs the app. Everything else works with
        // the abstract Agent. To run a local Ollama model instead, use:
        //     return new LocalAgent(tools, systemPrompt);
        return CreateGeminiAgent(tools, systemPrompt);
    }

    private static CloudAgent CreateGeminiAgent(IReadOnlyList<IAgentTool> tools, string systemPrompt)
    {
        string apiKey = RequireEnvironmentVariable("GEMINI_API_KEY", "Get a key at https://aistudio.google.com/apikey.");
        return new CloudAgent(new GeminiChatModelClient(apiKey), tools, systemPrompt);
    }

    /// <summary>
    /// Creates the Spotify and screen-reading tools. Requests the first Spotify token right
    /// away, so wrong credentials are reported at startup rather than on the first command.
    /// </summary>
    private static async Task<IReadOnlyList<IAgentTool>> CreateToolsAsync(ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        string clientId = RequireEnvironmentVariable("SPOTIFY_CLIENT_ID", "Add it to the .env file.");
        string clientSecret = RequireEnvironmentVariable("SPOTIFY_CLIENT_SECRET", "Add it to the .env file.");

        var spotifyHttpClient = new HttpClient();
        var spotifyAuth = new SpotifyClientCredentialsTokenProvider(clientId, clientSecret, spotifyHttpClient);
        await spotifyAuth.GetAccessTokenAsync(cancellationToken);

        return
        [
            new SearchSpotifyTool(spotifyHttpClient, spotifyAuth),
            new PlaySpotifySongTool(spotifyHttpClient, spotifyAuth, loggerFactory.CreateLogger<PlaySpotifySongTool>()),
            new ReadScreenTextTool(),
        ];
    }

    private static string RequireEnvironmentVariable(string name, string hint)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"{name} is missing. {hint}")
            : value;
    }
}
