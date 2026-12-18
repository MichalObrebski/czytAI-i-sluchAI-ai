using System.Text.Json;
using CzytAI.Contracts.Agents;

namespace CzytAI.Contracts.Environment;

public sealed record EnvironmentSignal(
    string SourceId,
    string LocationLabel,
    bool StartsNewContext,
    bool IsExplicitJump,
    int DebounceMs,
    string? FreshStartReason = null);

public enum EnvironmentUpdateKind {
    None,
    FreshStart,
    Incremental,
}

public sealed record EnvironmentUpdate(
    EnvironmentUpdateKind Kind,
    string FreshStartReason,
    string CurrentLocationLabel,
    string WindowLabel,
    string? NewSegmentLabel,
    int WindowSize,
    bool IsJump,
    bool HasReadableContent,
    string ContentText,
    string? EmptyContentNotice = null);

public sealed record AgentToolDescriptor(
    string Name,
    string Description,
    JsonElement ParametersSchema);

public interface ISoundtrackEnvironment {
    bool IsConnected { get; }
    string? EnvironmentId { get; }
    string? DisplayName { get; }
    string? PromptInstructions { get; }
    string? PromptEmptyHint { get; }
    bool HasActiveContext { get; }
    IReadOnlyList<AgentToolDescriptor> DeclaredTools { get; }
    IReadOnlyList<IAgentTool> RemoteTools { get; }

    event Action? StateChanged;
    event Action<EnvironmentSignal>? ContextChanged;
    event Action? ContextReset;

    Task<EnvironmentUpdate?> PrepareUpdateAsync(
        bool forceFreshStart,
        string? explicitReason = null,
        CancellationToken cancellationToken = default);
}
