using czytAI_i_sluchAI_ai.Agents.Messages;
using czytAI_i_sluchAI_ai.Agents.Prompts;

namespace czytAI_i_sluchAI_ai.Agents;

/// <summary>
/// Base class of every agent. Runs the conversation loop: sends the conversation to the
/// model, runs the tools the model asks for, sends their results back, and repeats until
/// the model answers with plain text.
/// </summary>
/// <remarks>
/// Subclasses only decide how to talk to a model (<see cref="CompleteAsync"/>). The rest
/// of the app works with this type and does not know which model or API is behind it.
/// </remarks>
public abstract class Agent
{
    // Upper bound of model calls per prompt, so a model that keeps calling tools cannot loop forever.
    private const int MaxToolIterations = 10;

    private readonly ISystemPromptProvider _systemPrompt;

    protected Agent(IEnumerable<IAgentTool> tools, ISystemPromptProvider systemPrompt)
    {
        ArgumentNullException.ThrowIfNull(tools);

        Tools = tools.ToList();
        _systemPrompt = systemPrompt ?? throw new ArgumentNullException(nameof(systemPrompt));
    }

    /// <summary>Raised with the tool's name right before the tool runs.</summary>
    public event Action<string>? ToolCalled;

    /// <summary>Short human-readable description, such as the model in use.</summary>
    public abstract string Description { get; }

    /// <summary>Tools the model may call.</summary>
    protected IReadOnlyList<IAgentTool> Tools { get; }

    /// <summary>
    /// Sends one prompt and returns the model's final answer.
    /// Every prompt starts a new conversation; earlier prompts are not remembered.
    /// </summary>
    public async Task<string> SendAsync(string userPrompt, CancellationToken cancellationToken = default)
    {
        var conversation = new List<AgentMessage>
        {
            AgentMessage.System(_systemPrompt.GetSystemPrompt()),
            AgentMessage.User(userPrompt),
        };

        for (int i = 0; i < MaxToolIterations; i++)
        {
            var reply = await CompleteAsync(conversation, cancellationToken);
            if (reply.ToolCalls.Count == 0)
            {
                return reply.Content ?? string.Empty;
            }

            // The model's message goes back unchanged, followed by one result per requested call.
            conversation.Add(reply);
            foreach (var call in reply.ToolCalls)
            {
                ToolCalled?.Invoke(call.Name);
                string result = await ExecuteToolAsync(call, cancellationToken);
                conversation.Add(AgentMessage.ToolResult(call, result));
            }
        }

        return "Error: too many tool calls in a single request.";
    }

    /// <summary>
    /// Sends the conversation to the model and returns its reply: either text, or tool calls
    /// in <see cref="AgentMessage.ToolCalls"/>. Tool declarations come from <see cref="Tools"/>.
    /// </summary>
    protected abstract Task<AgentMessage> CompleteAsync(IReadOnlyList<AgentMessage> conversation, CancellationToken cancellationToken);

    private async Task<string> ExecuteToolAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        var tool = Tools.FirstOrDefault(t => t.Name == call.Name);
        if (tool is null)
        {
            return $"Error: Tool '{call.Name}' not found.";
        }

        try
        {
            return await tool.ExecuteAsync(call.Arguments, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The error goes back to the model as the tool's result, so it can react to it
            // instead of the whole prompt failing.
            return $"Tool execution error: {ex.Message}";
        }
    }
}
