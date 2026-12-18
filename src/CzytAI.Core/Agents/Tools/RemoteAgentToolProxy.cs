using System.Text.Json;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Core.Ipc;

namespace CzytAI.Core.Agents.Tools;

/// <summary>
/// Proxies an <see cref="IAgentTool"/> declared by a connected remote environment over
/// <see cref="RemoteEnvironmentHost"/> (<c>env.invoke_tool</c>).
/// </summary>
public sealed class RemoteAgentToolProxy : IAgentTool {
    private readonly Func<string, JsonElement, CancellationToken, Task<string>> _invokeAsync;

    public RemoteAgentToolProxy(AgentToolDescriptor descriptor, RemoteEnvironmentHost host)
        : this(
            descriptor,
            (host ?? throw new ArgumentNullException(nameof(host))).InvokeToolAsync) {
    }

    public RemoteAgentToolProxy(
        AgentToolDescriptor descriptor,
        Func<string, JsonElement, CancellationToken, Task<string>> invokeAsync) {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Name);

        Name = descriptor.Name;
        Description = descriptor.Description ?? string.Empty;
        ParametersSchema = descriptor.ParametersSchema.ValueKind == JsonValueKind.Undefined
            ? AgentToolCall.EmptyArguments()
            : descriptor.ParametersSchema.Clone();
        _invokeAsync = invokeAsync ?? throw new ArgumentNullException(nameof(invokeAsync));
    }

    public string Name { get; }

    public string Description { get; }

    public object ParametersSchema { get; }

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken) {
        try {
            return await _invokeAsync(Name, arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        }
        catch (OperationCanceledException ex) {
            return $"Error: Remote tool '{Name}' timed out or was interrupted ({ex.Message}).";
        }
        catch (Exception ex) {
            return $"Error: Remote tool '{Name}' failed: {ex.Message}";
        }
    }
}
