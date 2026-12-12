using System.Text.Json;

namespace czytAI_i_sluchAI_ai.Agents;

/// <summary>
/// A tool the model may call. A tool reports a failure (bad arguments, a service that did not
/// do what was asked) by throwing: the agent and the MCP server both turn the exception into
/// an error result the model can read.
/// </summary>
public interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    object ParametersSchema { get; }

    /// <summary>Hints about the tool's effects, for clients that ask before running a tool.</summary>
    AgentToolHints Hints { get; }

    Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>
/// What running a tool does, as MCP tool annotations describe it.
/// </summary>
/// <param name="Title">Name shown to people, e.g. in a client's approval prompt.</param>
/// <param name="ReadOnly">The tool changes nothing; it only reads.</param>
/// <param name="OpenWorld">The tool reaches outside this computer, such as a web API.</param>
public sealed record AgentToolHints(string Title, bool ReadOnly, bool OpenWorld);
