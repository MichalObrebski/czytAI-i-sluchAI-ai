using System.Text;
using czytAI_i_sluchAI_ai.Agents;
using czytAI_i_sluchAI_ai.Core;

namespace czytAI_i_sluchAI_ai.MVVM.ViewModels;

/// <summary>
/// State and actions of the main window: the conversation log, the prompt being typed,
/// and sending prompts to the agent. Knows nothing about WPF controls.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private const string PresetPrompt = "Read the lecture on my screen and determine its core subject and vibe. To give me maximum immersion while I consume the text, play a specific, perfectly fitting background song.";

    private readonly Func<CancellationToken, Task<Agent>> _agentFactory;

    // Log lines may arrive from background threads, so appends to the conversation are serialized.
    private readonly object _conversationLock = new();
    private readonly StringBuilder _conversation = new();

    private Agent? _agent;
    private string _promptText = string.Empty;
    private bool _showConversation = true;

    /// <param name="agentFactory">
    /// Creates the agent. Any exception it throws is shown in the conversation as an error,
    /// so its message should tell the user what to fix (for example, a missing key).
    /// </param>
    public MainViewModel(Func<CancellationToken, Task<Agent>> agentFactory)
    {
        _agentFactory = agentFactory ?? throw new ArgumentNullException(nameof(agentFactory));

        SendPromptCommand = new AsyncRelayCommand(SendTypedPromptAsync, () => IsReady);
        SendPresetPromptCommand = new AsyncRelayCommand(() => SendPromptAsync(PresetPrompt), () => IsReady);
    }

    public AsyncRelayCommand SendPromptCommand { get; }

    public AsyncRelayCommand SendPresetPromptCommand { get; }

    /// <summary>Whole conversation as displayed in the window.</summary>
    public string ConversationText
    {
        get
        {
            lock (_conversationLock)
            {
                return _conversation.ToString();
            }
        }
    }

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
            AppendLine("System: Connecting to Spotify.");
            var agent = await _agentFactory(cancellationToken);
            agent.ToolCalled += toolName => AppendLine($"Tool used: {toolName}");

            _agent = agent;
            OnPropertyChanged(nameof(IsReady));
            AsyncRelayCommand.RaiseCanExecuteChanged();

            AppendLine($"System: Ready, using {agent.Description}. Ask me to search for a song!");
            AppendLine();
        }
        catch (Exception ex)
        {
            AppendLine($"System Error: Could not initialize Spotify agent. {ex.Message}");
            AppendLine();
        }
    }

    /// <summary>
    /// Adds a line to the conversation. Safe to call from any thread.
    /// </summary>
    public void AppendLine(string line = "")
    {
        lock (_conversationLock)
        {
            _conversation.Append(line).Append("\r\n");
        }

        // WPF marshals property change notifications of simple bindings to the UI thread itself.
        OnPropertyChanged(nameof(ConversationText));
    }

    private Task SendTypedPromptAsync()
    {
        var prompt = PromptText;

        // The box is cleared only for typed prompts, so the preset never wipes a draft.
        PromptText = string.Empty;
        return SendPromptAsync(prompt);
    }

    private async Task SendPromptAsync(string prompt)
    {
        prompt = prompt.Trim();
        if (prompt.Length == 0 || _agent is null)
        {
            return;
        }

        AppendLine($"You: {prompt}");
        try
        {
            var answer = await _agent.SendAsync(prompt);
            AppendLine($"Assistant: {answer}");
        }
        catch (Exception ex)
        {
            AppendLine($"Error: {ex.Message}");
        }

        AppendLine();
    }
}
