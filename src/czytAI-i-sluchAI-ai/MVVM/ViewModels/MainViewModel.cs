using czytAI_i_sluchAI_ai.Agents;
using czytAI_i_sluchAI_ai.Agents.Prompts;
using czytAI_i_sluchAI_ai.Core;
using czytAI_i_sluchAI_ai.MVVM.Models;
using czytAI_i_sluchAI_ai.Services.ScreenText;

namespace czytAI_i_sluchAI_ai.MVVM.ViewModels;

/// <summary>
/// State and actions of the main window: the prompt being typed and sending prompts to the
/// agent. The conversation text itself lives in <see cref="ConversationLog"/>.
/// Knows nothing about WPF controls.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    // Sent together with the screen text, which the preset reads first (see SendPresetPromptAsync).
    private const string PresetPrompt = "Determine the core subject and vibe of the text from my screen below. To give me maximum immersion while I read it, play a specific, perfectly fitting background song.";

    private readonly ConversationLog _log;
    private readonly IScreenTextReader _screenTextReader;
    private readonly Func<CancellationToken, Task<Agent>> _agentFactory;

    private Agent? _agent;
    private string _promptText = string.Empty;
    private bool _showConversation = true;

    /// <param name="agentFactory">
    /// Creates the agent. Any exception it throws is shown in the conversation as an error,
    /// so its message should tell the user what to fix (for example, a missing key).
    /// </param>
    /// <param name="screenTextReader">Reads the screen for the preset; the agent has no screen tool.</param>
    public MainViewModel(
        ConversationLog log,
        IScreenTextReader screenTextReader,
        Func<CancellationToken, Task<Agent>> agentFactory)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _screenTextReader = screenTextReader ?? throw new ArgumentNullException(nameof(screenTextReader));
        _agentFactory = agentFactory ?? throw new ArgumentNullException(nameof(agentFactory));

        // WPF marshals property change notifications of simple bindings to the UI thread itself,
        // so lines added from background threads still refresh the window.
        _log.Changed += () => OnPropertyChanged(nameof(ConversationText));

        SendPromptCommand = new AsyncRelayCommand(SendTypedPromptAsync, () => IsReady);
        SendPresetPromptCommand = new AsyncRelayCommand(SendPresetPromptAsync, () => IsReady);
    }

    public AsyncRelayCommand SendPromptCommand { get; }

    public AsyncRelayCommand SendPresetPromptCommand { get; }

    /// <summary>Whole conversation as displayed in the window.</summary>
    public string ConversationText => _log.Text;

    public string PromptText
    {
        get => _promptText;
        set => SetProperty(ref _promptText, value);
    }

    public bool ShowConversation
    {
        get => _showConversation;
        set => SetProperty(ref _showConversation, value);
    }

    /// <summary>True once the agent has been created; the inputs are disabled until then.</summary>
    public bool IsReady => _agent is not null;

    /// <summary>
    /// Creates the agent. Called once by the view after it is shown.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _log.AppendLine("System: Starting the agent.");
            var agent = await _agentFactory(cancellationToken);
            agent.ToolCalled += toolName => _log.AppendLine($"Tool used: {toolName}");

            _agent = agent;
            OnPropertyChanged(nameof(IsReady));
            AsyncRelayCommand.RaiseCanExecuteChanged();

            _log.AppendLine($"System: Ready, using {agent.Description}. Ask me to search for a song!");
            _log.AppendLine();
        }
        catch (Exception ex)
        {
            ShowSystemError($"Could not initialize the agent. {ex.Message}");
        }
    }

    /// <summary>Shows an error that is not caused by a prompt, such as a failed startup step.</summary>
    public void ShowSystemError(string message)
    {
        _log.AppendLine($"System Error: {message}");
        _log.AppendLine();
    }

    private Task SendTypedPromptAsync()
    {
        var prompt = PromptText;

        // The box is cleared only for typed prompts, so the preset never wipes a draft.
        PromptText = string.Empty;
        return SendPromptAsync(prompt);
    }

    /// <summary>
    /// Reads the screen first, then sends the preset with the screen text attached. Extraction
    /// and handing over are separate steps: the agent only ever sees the finished message.
    /// </summary>
    private async Task SendPresetPromptAsync()
    {
        if (_agent is null)
        {
            return;
        }

        _log.AppendLine($"You: {PresetPrompt}");

        string screenText;
        try
        {
            screenText = await _screenTextReader.ReadAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.AppendLine($"Error: Could not read the screen. {ex.Message}");
            _log.AppendLine();
            return;
        }

        // The window shows only the length; the full text goes to the model.
        _log.AppendLine($"System: Read {screenText.Length} characters of text from the screen.");
        await AskAgentAsync($"{PresetPrompt}\n\n{ScreenTextMessage.FromUser(screenText)}");
    }

    private async Task SendPromptAsync(string prompt)
    {
        prompt = prompt.Trim();
        if (prompt.Length == 0 || _agent is null)
        {
            return;
        }

        _log.AppendLine($"You: {prompt}");
        await AskAgentAsync(prompt);
    }

    /// <summary>Sends a message, already shown in the conversation, and shows the answer.</summary>
    private async Task AskAgentAsync(string message)
    {
        if (_agent is null)
        {
            return;
        }

        try
        {
            var answer = await _agent.SendAsync(message);
            _log.AppendLine($"Assistant: {answer}");
        }
        catch (Exception ex)
        {
            _log.AppendLine($"Error: {ex.Message}");
        }

        _log.AppendLine();
    }
}
