using System.Text.Json;

namespace czytAI_i_sluchAI_ai.Agents.Messages;

public enum AgentRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>
/// One message of a conversation, in a form that does not depend on any model API.
/// Each model client translates these to and from its own wire format.
/// </summary>
public sealed record AgentMessage(AgentRole Role, string? Content)
{
    /// <summary>Tools the model asked to call (assistant messages only).</summary>
    public IReadOnlyList<AgentToolCall> ToolCalls { get; init; } = [];

    /// <summary>Id of the call this message answers (tool messages only).</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Name of the tool that produced this result (tool messages only).</summary>
    public string? ToolName { get; init; }

    /// <summary>
    /// The model's original response, kept untouched by the client that produced it.
    /// Some APIs require their own message to be sent back exactly as received
    /// (for example, Gemini's thought signatures on tool calls). Only the client that
    /// created this value reads it; everyone else ignores it.
    /// </summary>
    public object? ProviderState { get; init; }

    public static AgentMessage System(string content) => new(AgentRole.System, content);

    public static AgentMessage User(string content) => new(AgentRole.User, content);

    public static AgentMessage ToolResult(AgentToolCall call, string result) =>
        new(AgentRole.Tool, result) { ToolCallId = call.Id, ToolName = call.Name };
}

/// <summary>
/// A request from the model to run one tool.
/// </summary>
/// <param name="Id">Identifier that links the tool's result to this call.</param>
/// <param name="Name">Name of the tool, as declared by <see cref="IAgentTool.Name"/>.</param>
/// <param name="Arguments">Arguments as a JSON object.</param>
public sealed record AgentToolCall(string Id, string Name, JsonElement Arguments)
{
    /// <summary>
    /// Normalizes tool arguments to a JSON object. Some APIs send them as an object,
    /// others as a string that contains JSON.
    /// </summary>
    public static JsonElement ParseArguments(JsonElement arguments)
    {
        if (arguments.ValueKind == JsonValueKind.String)
        {
            using var document = JsonDocument.Parse(arguments.GetString() is { Length: > 0 } text ? text : "{}");
            return document.RootElement.Clone();
        }

        if (arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return EmptyArguments();
        }

        return arguments.Clone();
    }

    public static JsonElement EmptyArguments()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}
