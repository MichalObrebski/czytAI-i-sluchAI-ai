using System.Text.Json;

namespace CzytAI.Contracts.Agents;

public interface IAgentTool {
    string Name { get; }
    string Description { get; }
    object ParametersSchema { get; }
    Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken);
}
