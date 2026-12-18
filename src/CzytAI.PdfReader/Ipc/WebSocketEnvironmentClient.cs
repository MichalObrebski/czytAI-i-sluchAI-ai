using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Ipc;
using CzytAI.PdfReader.Services;

namespace CzytAI.PdfReader.Ipc;

/// <summary>
/// Localhost WebSocket JSON-RPC 2.0 client that connects <see cref="PdfReaderEnvironment"/>
/// to the standalone Agent Companion App with automatic reconnection backoff.
/// </summary>
public sealed class WebSocketEnvironmentClient : IAsyncDisposable, IDisposable {
    public const int DefaultPort = 17420;
    public const string PortEnvironmentVariable = "AGENT_IPC_PORT";
    private const int MaxInboundMessageBytes = 8 * 1024 * 1024;
    private const int ReceiveBufferBytes = 16 * 1024;

    public static readonly IReadOnlyList<TimeSpan> DefaultReconnectDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(5),
    ];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly PdfReaderEnvironment _environment;
    private readonly IReadOnlyList<TimeSpan> _reconnectDelays;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private ClientWebSocket? _activeSocket;
    private bool _isConnected;
    private bool _started;
    private bool _disposed;

    public WebSocketEnvironmentClient(
        PdfReaderEnvironment environment,
        int? port = null,
        IReadOnlyList<TimeSpan>? reconnectDelays = null)
        : this(environment, BuildEndpointUri(ResolvePort(port)), reconnectDelays) {
    }

    public WebSocketEnvironmentClient(
        PdfReaderEnvironment environment,
        Uri serverUri,
        IReadOnlyList<TimeSpan>? reconnectDelays = null) {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        ServerUri = serverUri ?? throw new ArgumentNullException(nameof(serverUri));
        _reconnectDelays = reconnectDelays is { Count: > 0 } ? reconnectDelays : DefaultReconnectDelays;

        _environment.ContextChanged += OnEnvironmentContextChanged;
        _environment.ContextReset += OnEnvironmentContextReset;
    }

    public Uri ServerUri { get; }

    public bool IsConnected {
        get { lock (_stateLock) return _isConnected; }
    }

    public string ConnectionStatusText => IsConnected ? "Agent Connected" : "Agent Offline";

    public event Action<bool>? ConnectionStateChanged;

    public static int ResolvePort(int? explicitPort = null) {
        if (explicitPort.HasValue) {
            return explicitPort.Value is > 0 and <= 65535 ? explicitPort.Value : DefaultPort;
        }

        return ParsePort(Environment.GetEnvironmentVariable(PortEnvironmentVariable));
    }

    public static int ParsePort(string? raw) =>
        int.TryParse(raw?.Trim(), out int port) && port is > 0 and <= 65535
            ? port
            : DefaultPort;

    public static Uri BuildEndpointUri(int port) {
        int validPort = port is > 0 and <= 65535 ? port : DefaultPort;
        return new Uri($"ws://127.0.0.1:{validPort}/env");
    }

    public TimeSpan GetReconnectDelay(int failureAttemptIndex) {
        int idx = Math.Clamp(failureAttemptIndex, 0, _reconnectDelays.Count - 1);
        return _reconnectDelays[idx];
    }

    public void Start() {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateLock) {
            if (_started) {
                return;
            }

            _started = true;
            _runCts = new CancellationTokenSource();
            _runTask = Task.Run(() => RunConnectionLoopAsync(_runCts.Token));
        }
    }

    public async Task StopAsync() {
        CancellationTokenSource? cts;
        Task? runTask;
        ClientWebSocket? active;

        lock (_stateLock) {
            if (!_started) {
                return;
            }

            _started = false;
            cts = _runCts;
            _runCts = null;
            runTask = _runTask;
            _runTask = null;
            active = _activeSocket;
            _activeSocket = null;
        }

        SetConnected(false);

        if (cts is not null) {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (active is not null) {
            try {
                if (active.State is WebSocketState.Open or WebSocketState.CloseReceived) {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await active.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch {
                // Best-effort close on shutdown.
            }
        }

        if (runTask is not null) {
            try {
                await runTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                // Expected on stop.
            }
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        _environment.ContextChanged -= OnEnvironmentContextChanged;
        _environment.ContextReset -= OnEnvironmentContextReset;

        await StopAsync().ConfigureAwait(false);
        _sendGate.Dispose();
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        _environment.ContextChanged -= OnEnvironmentContextChanged;
        _environment.ContextReset -= OnEnvironmentContextReset;

        CancellationTokenSource? cts;
        Task? runTask;
        lock (_stateLock) {
            _started = false;
            cts = _runCts;
            _runCts = null;
            runTask = _runTask;
            _runTask = null;
            _activeSocket = null;
        }

        SetConnected(false);

        try {
            cts?.Cancel();
            if (runTask is not null) {
                runTask.Wait(TimeSpan.FromSeconds(2));
            }
            cts?.Dispose();
        }
        catch {
            // Ignore shutdown/disposal errors.
        }

        _sendGate.Dispose();
    }

    private async Task RunConnectionLoopAsync(CancellationToken ct) {
        int backoffAttempt = 0;

        while (!ct.IsCancellationRequested) {
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);

            try {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                await ws.ConnectAsync(ServerUri, connectCts.Token).ConfigureAwait(false);

                backoffAttempt = 0;

                await SendInitialHandshakeAsync(ws, ct).ConfigureAwait(false);
                await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                break;
            }
            catch {
                // Expected when AgentApp is offline or connection drops; retry with backoff.
            }
            finally {
                lock (_stateLock) {
                    if (ReferenceEquals(_activeSocket, ws)) {
                        _activeSocket = null;
                    }
                }

                SetConnected(false);
            }

            if (ct.IsCancellationRequested) {
                break;
            }

            TimeSpan delay = GetReconnectDelay(backoffAttempt);
            if (backoffAttempt < _reconnectDelays.Count - 1) {
                backoffAttempt++;
            }

            try {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                break;
            }
        }
    }

    private async Task SendInitialHandshakeAsync(ClientWebSocket ws, CancellationToken ct) {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            EnvHelloParams hello = _environment.BuildHelloParams();
            await SendJsonLockedAsync(ws, CreateNotification(EnvironmentIpcMethods.Hello, hello), ct).ConfigureAwait(false);

            EnvContextChangedParams? activeSignal = _environment.ResetProgressAndGetActiveContextSignal();
            if (activeSignal is not null) {
                await SendJsonLockedAsync(ws, CreateNotification(EnvironmentIpcMethods.ContextChanged, activeSignal), ct).ConfigureAwait(false);
            }

            lock (_stateLock) {
                _activeSocket = ws;
            }
        }
        finally {
            _sendGate.Release();
        }

        SetConnected(true);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct) {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferBytes);
        try {
            using var ms = new MemoryStream();

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open) {
                ValueWebSocketReceiveResult result = await ws.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close) {
                    if (ws.State == WebSocketState.CloseReceived) {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Ack", ct).ConfigureAwait(false);
                    }
                    break;
                }

                if (result.MessageType != WebSocketMessageType.Text) {
                    if (result.EndOfMessage) {
                        ms.SetLength(0);
                    }
                    continue;
                }

                if (ms.Length + result.Count > MaxInboundMessageBytes) {
                    throw new InvalidOperationException("Inbound WebSocket message exceeded maximum allowed size.");
                }

                if (result.Count > 0) {
                    ms.Write(buffer, 0, result.Count);
                }

                if (!result.EndOfMessage) {
                    continue;
                }

                string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                ms.SetLength(0);

                if (!string.IsNullOrWhiteSpace(json)) {
                    _ = DispatchIncomingRequestAsync(ws, json, ct);
                }
            }
        }
        finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task DispatchIncomingRequestAsync(ClientWebSocket ws, string rawJson, CancellationToken ct) {
        JsonRpcRequest? request;
        try {
            request = JsonSerializer.Deserialize<JsonRpcRequest>(rawJson, JsonOptions);
        }
        catch (JsonException ex) {
            await TrySendResponseAsync(
                ws,
                CreateErrorResponse(null, JsonRpcErrorCodes.ParseError, $"Invalid JSON-RPC payload: {ex.Message}"),
                ct).ConfigureAwait(false);
            return;
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Method)) {
            if (request?.Id is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } invalidId) {
                await TrySendResponseAsync(
                    ws,
                    CreateErrorResponse(invalidId.Clone(), JsonRpcErrorCodes.InvalidRequest, "Invalid JSON-RPC request."),
                    ct).ConfigureAwait(false);
            }
            return;
        }

        // Notifications have no id; no response is expected.
        if (request.Id is not { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } rawId) {
            return;
        }

        JsonElement id = rawId.Clone();

        try {
            JsonRpcResponse response = request.Method switch {
                EnvironmentIpcMethods.PrepareUpdate => await HandlePrepareUpdateAsync(id, request.Params, ct).ConfigureAwait(false),
                EnvironmentIpcMethods.InvokeTool => await HandleInvokeToolAsync(id, request.Params, ct).ConfigureAwait(false),
                _ => CreateErrorResponse(id, JsonRpcErrorCodes.MethodNotFound, $"Method '{request.Method}' is not supported by PDF Reader.")
            };

            await TrySendResponseAsync(ws, response, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Shutting down.
        }
        catch (Exception ex) {
            await TrySendResponseAsync(
                ws,
                CreateErrorResponse(id, JsonRpcErrorCodes.InternalError, ex.Message),
                ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonRpcResponse> HandlePrepareUpdateAsync(
        JsonElement id,
        JsonElement? rawParams,
        CancellationToken ct) {
        EnvPrepareUpdateParams? parameters;
        try {
            parameters = rawParams is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } p
                ? p.Deserialize<EnvPrepareUpdateParams>(JsonOptions)
                : new EnvPrepareUpdateParams(ForceFreshStart: false);
        }
        catch (JsonException ex) {
            return CreateErrorResponse(id, JsonRpcErrorCodes.InvalidParams, $"Invalid params for {EnvironmentIpcMethods.PrepareUpdate}: {ex.Message}");
        }

        if (parameters is null) {
            return CreateErrorResponse(id, JsonRpcErrorCodes.InvalidParams, $"Missing params for {EnvironmentIpcMethods.PrepareUpdate}.");
        }

        try {
            EnvironmentUpdate update = await _environment.PrepareUpdateAsync(parameters, ct).ConfigureAwait(false);
            JsonElement resultElement = JsonSerializer.SerializeToElement(update, JsonOptions);
            return new JsonRpcResponse {
                Id = id,
                Result = resultElement
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        }
        catch (Exception ex) {
            return CreateErrorResponse(id, JsonRpcErrorCodes.InternalError, ex.Message);
        }
    }

    private async Task<JsonRpcResponse> HandleInvokeToolAsync(
        JsonElement id,
        JsonElement? rawParams,
        CancellationToken ct) {
        EnvInvokeToolParams? parameters;
        try {
            parameters = rawParams is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } p
                ? p.Deserialize<EnvInvokeToolParams>(JsonOptions)
                : null;
        }
        catch (JsonException ex) {
            return CreateErrorResponse(id, JsonRpcErrorCodes.InvalidParams, $"Invalid params for {EnvironmentIpcMethods.InvokeTool}: {ex.Message}");
        }

        if (parameters is null || string.IsNullOrWhiteSpace(parameters.Name)) {
            return CreateErrorResponse(id, JsonRpcErrorCodes.InvalidParams, $"Invalid or missing tool name for {EnvironmentIpcMethods.InvokeTool}.");
        }

        try {
            EnvInvokeToolResult result = await _environment.InvokeToolAsync(parameters, ct).ConfigureAwait(false);
            JsonElement resultElement = JsonSerializer.SerializeToElement(result, JsonOptions);
            return new JsonRpcResponse {
                Id = id,
                Result = resultElement
            };
        }
        catch (KeyNotFoundException ex) {
            return CreateErrorResponse(id, JsonRpcErrorCodes.MethodNotFound, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        }
        catch (Exception ex) {
            return CreateErrorResponse(id, JsonRpcErrorCodes.ToolExecutionError, ex.Message);
        }
    }

    private void OnEnvironmentContextChanged(EnvContextChangedParams signal) {
        _ = SendNotificationSafeAsync(EnvironmentIpcMethods.ContextChanged, signal);
    }

    private void OnEnvironmentContextReset(EnvContextResetParams reset) {
        _ = SendNotificationSafeAsync(EnvironmentIpcMethods.ContextReset, reset);
    }

    private async Task SendNotificationSafeAsync<TParams>(string method, TParams payload) {
        CancellationToken ct;
        ClientWebSocket? ws;
        lock (_stateLock) {
            ws = _activeSocket;
            ct = _runCts?.Token ?? CancellationToken.None;
        }

        if (ws is null || ws.State != WebSocketState.Open || ct.IsCancellationRequested) {
            return;
        }

        try {
            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            try {
                if (!ReferenceEquals(_activeSocket, ws) || ws.State != WebSocketState.Open) {
                    return;
                }

                await SendJsonLockedAsync(ws, CreateNotification(method, payload), ct).ConfigureAwait(false);
            }
            finally {
                _sendGate.Release();
            }
        }
        catch {
            // Connection may drop mid-send; reconnect loop handles re-sync cleanly.
        }
    }

    private async Task TrySendResponseAsync(ClientWebSocket ws, JsonRpcResponse response, CancellationToken ct) {
        if (ws.State != WebSocketState.Open || ct.IsCancellationRequested) {
            return;
        }

        try {
            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            try {
                if (ws.State != WebSocketState.Open) {
                    return;
                }

                await SendJsonLockedAsync(ws, response, ct).ConfigureAwait(false);
            }
            finally {
                _sendGate.Release();
            }
        }
        catch {
            // Ignore send failure if socket closed before reply could be sent.
        }
    }

    private static async Task SendJsonLockedAsync<TPayload>(ClientWebSocket ws, TPayload payload, CancellationToken ct) {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private static JsonRpcNotification CreateNotification<TParams>(string method, TParams payload) =>
        new() {
            Method = method,
            Params = JsonSerializer.SerializeToElement(payload, JsonOptions)
        };

    private static JsonRpcResponse CreateErrorResponse(JsonElement? id, int code, string message) =>
        new() {
            Id = id,
            Error = new JsonRpcError(code, message)
        };

    private void SetConnected(bool connected) {
        bool changed;
        lock (_stateLock) {
            changed = _isConnected != connected;
            _isConnected = connected;
        }

        if (changed) {
            ConnectionStateChanged?.Invoke(connected);
        }
    }
}
