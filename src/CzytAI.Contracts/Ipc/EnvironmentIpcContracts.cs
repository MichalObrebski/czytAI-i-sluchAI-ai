using System.Text.Json;
using System.Text.Json.Serialization;
using CzytAI.Contracts.Environment;

namespace CzytAI.Contracts.Ipc;

public static class EnvironmentIpcMethods {
    public const string Hello = "env.hello";
    public const string ContextChanged = "env.context_changed";
    public const string ContextReset = "env.context_reset";
    public const string PrepareUpdate = "env.prepare_update";
    public const string InvokeTool = "env.invoke_tool";
}

public static class JsonRpcErrorCodes {
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int EnvironmentUnavailable = -32000;
    public const int ToolExecutionError = -32001;
}

public sealed record JsonRpcRequest {
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Params { get; init; }
}

public sealed record JsonRpcNotification {
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Params { get; init; }
}

public sealed record JsonRpcResponse {
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Result { get; init; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonRpcError? Error { get; init; }
}

public sealed record JsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Data = null);

public sealed record EnvHelloParams(
    string EnvId,
    string DisplayName,
    string PromptInstructions,
    string PromptEmptyHint,
    bool HasActiveContext,
    IReadOnlyList<AgentToolDescriptor> Tools);

public sealed record EnvContextChangedParams(
    string SourceId,
    string LocationLabel,
    bool StartsNewContext,
    bool IsExplicitJump,
    int DebounceMs,
    string? FreshStartReason = null);

public sealed record EnvContextResetParams(string? Reason = null);

public sealed record EnvPrepareUpdateParams(bool ForceFreshStart, string? ExplicitReason = null);

public sealed record EnvInvokeToolParams(string Name, JsonElement Arguments);

public sealed record EnvInvokeToolResult(string Output);
