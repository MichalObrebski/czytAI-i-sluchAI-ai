using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;

namespace CzytAI.Core.Agents;

/// <summary>
/// Base class of every agent. Runs the conversation loop: sends the conversation to the
/// model, runs the tools the model asks for, sends their results back, and repeats until
/// the model answers with plain text.
/// </summary>
public abstract class Agent {
    private const int MaxToolIterations = 15;

    private readonly Func<IReadOnlyList<IAgentTool>> _toolSource;
    private readonly ISystemPromptProvider _systemPrompt;

    protected Agent(
        Func<IReadOnlyList<IAgentTool>> toolSource,
        ISystemPromptProvider systemPrompt) {
        _toolSource = toolSource ?? throw new ArgumentNullException(nameof(toolSource));
        _systemPrompt = systemPrompt ?? throw new ArgumentNullException(nameof(systemPrompt));
    }

    protected Agent(
        IEnumerable<IAgentTool> staticTools,
        ISoundtrackEnvironment? environment,
        ISystemPromptProvider systemPrompt)
        : this(CreateCombinedToolSource(staticTools, environment), systemPrompt) {
    }

    protected Agent(IEnumerable<IAgentTool> tools, ISystemPromptProvider systemPrompt)
        : this(CreateStaticToolSource(tools), systemPrompt) {
    }

    /// <summary>Raised with the tool's name right before the tool runs.</summary>
    public event Action<string>? ToolCalled;

    /// <summary>Short human-readable description, such as the model in use.</summary>
    public abstract string Description { get; }

    /// <summary>
    /// Resolves the current set of active tools, deduplicated by <see cref="IAgentTool.Name"/>.
    /// </summary>
    public IReadOnlyList<IAgentTool> GetActiveTools() => ResolveActiveTools();

    /// <summary>
    /// Sends one prompt and returns the model's final answer.
    /// Every prompt starts a new conversation; earlier prompts are not remembered.
    /// Snapshots active tools once at the start of the call so mid-turn environment changes
    /// cannot tear the tool declarations during a multi-step tool loop.
    /// </summary>
    public async Task<string> SendAsync(string userPrompt, CancellationToken cancellationToken = default) {
        IReadOnlyList<IAgentTool> activeTools = ResolveActiveTools();
        var conversation = new List<AgentMessage>
        {
            AgentMessage.System(_systemPrompt.GetSystemPrompt()),
            AgentMessage.User(userPrompt),
        };

        for (int i = 0; i < MaxToolIterations; i++) {
            AgentMessage reply = await CompleteAsync(conversation, activeTools, cancellationToken);
            if (reply.ToolCalls.Count == 0) {
                return reply.Content ?? string.Empty;
            }

            conversation.Add(reply);
            foreach (AgentToolCall call in reply.ToolCalls) {
                ToolCalled?.Invoke(call.Name);
                string result = await ExecuteToolAsync(call, activeTools, cancellationToken);
                conversation.Add(AgentMessage.ToolResult(call, result));
            }
        }

        return "Error: too many tool calls in a single request.";
    }

    protected abstract Task<AgentMessage> CompleteAsync(
        IReadOnlyList<AgentMessage> conversation,
        IReadOnlyList<IAgentTool> activeTools,
        CancellationToken cancellationToken);

    private IReadOnlyList<IAgentTool> ResolveActiveTools() {
        IReadOnlyList<IAgentTool> rawTools = _toolSource() ?? [];
        var deduplicated = new List<IAgentTool>(rawTools.Count);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (IAgentTool tool in rawTools) {
            if (tool is not null && !string.IsNullOrWhiteSpace(tool.Name) && seenNames.Add(tool.Name)) {
                deduplicated.Add(tool);
            }
        }

        return deduplicated;
    }

    private static async Task<string> ExecuteToolAsync(
        AgentToolCall call,
        IReadOnlyList<IAgentTool> activeTools,
        CancellationToken cancellationToken) {
        IAgentTool? tool = activeTools.FirstOrDefault(t => string.Equals(t.Name, call.Name, StringComparison.Ordinal));
        if (tool is null) {
            return $"Error: Tool '{call.Name}' not found.";
        }

        try {
            return await tool.ExecuteAsync(call.Arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        }
        catch (Exception ex) {
            return $"Tool execution error: {ex.Message}";
        }
    }

    private static Func<IReadOnlyList<IAgentTool>> CreateStaticToolSource(IEnumerable<IAgentTool> tools) {
        ArgumentNullException.ThrowIfNull(tools);
        IAgentTool[] snapshot = [.. tools];
        return () => snapshot;
    }

    private static Func<IReadOnlyList<IAgentTool>> CreateCombinedToolSource(
        IEnumerable<IAgentTool> staticTools,
        ISoundtrackEnvironment? environment) {
        ArgumentNullException.ThrowIfNull(staticTools);
        IAgentTool[] staticSnapshot = [.. staticTools];
        return environment is null
            ? () => staticSnapshot
            : () => {
                IReadOnlyList<IAgentTool> remoteTools = environment.RemoteTools;
                if (remoteTools.Count == 0) {
                    return staticSnapshot;
                }

                var combined = new List<IAgentTool>(staticSnapshot.Length + remoteTools.Count);
                combined.AddRange(staticSnapshot);
                combined.AddRange(remoteTools);
                return combined;
            };
    }
}
