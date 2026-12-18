using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Ipc;
using CzytAI.Core.Agents.Tools;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CzytAI.Core.Ipc;

/// <summary>
/// Loopback WebSocket JSON-RPC 2.0 server implementing <see cref="ISoundtrackEnvironment"/>
/// using <see cref="TcpListener"/> + manual RFC 6455 upgrade handshake + <see cref="WebSocket.CreateFromStream"/>.
/// Supports latest-wins session replacement, multi-frame message reassembly, and concurrent RPCs.
/// </summary>
public sealed class RemoteEnvironmentHost : ISoundtrackEnvironment, IAsyncDisposable, IDisposable {
    public const int DefaultPort = 17420;
    public const string WebSocketPath = "/env";
    public const int MaxHandshakeHeaderBytes = 16 * 1024;
    public const int MaxMessageBytes = 8 * 1024 * 1024;

    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultPrepareUpdateTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultInvokeToolTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) {
        PropertyNameCaseInsensitive = true
    };

    private readonly int _configuredPort;
    private readonly TimeSpan _prepareUpdateTimeout;
    private readonly TimeSpan _invokeToolTimeout;
    private readonly ILogger<RemoteEnvironmentHost> _logger;
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _stateLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _hostCts;
    private Task? _acceptLoopTask;
    private bool _started;
    private bool _disposed;
    private long _nextRpcId;

    private EnvSession? _activeSession;
    private string? _environmentId;
    private string? _displayName;
    private string? _promptInstructions;
    private string? _promptEmptyHint;
    private bool _hasActiveContext;
    private IReadOnlyList<AgentToolDescriptor> _declaredTools = [];
    private IReadOnlyList<IAgentTool> _remoteTools = [];

    public RemoteEnvironmentHost(ILogger<RemoteEnvironmentHost>? logger = null)
        : this(ResolvePortFromEnvironment(), logger) {
    }

    public RemoteEnvironmentHost(
        int port,
        ILogger<RemoteEnvironmentHost>? logger = null,
        TimeSpan? prepareUpdateTimeout = null,
        TimeSpan? invokeToolTimeout = null) {
        if (port is < 0 or > 65535) {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 0 and 65535.");
        }

        _configuredPort = port;
        _logger = logger ?? NullLogger<RemoteEnvironmentHost>.Instance;
        _prepareUpdateTimeout = prepareUpdateTimeout ?? DefaultPrepareUpdateTimeout;
        _invokeToolTimeout = invokeToolTimeout ?? DefaultInvokeToolTimeout;
        Port = port;
    }

    public static int ResolvePortFromEnvironment(string? rawValue = null) {
        string? raw = rawValue ?? Environment.GetEnvironmentVariable("AGENT_IPC_PORT");
        return !string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), out int parsed)
            && parsed is >= 1 and <= 65535
            ? parsed
            : DefaultPort;
    }

    public int Port { get; private set; }

    public Uri EndpointUri => new($"ws://127.0.0.1:{Port}{WebSocketPath}");

    public bool IsConnected {
        get { lock (_stateLock) return _activeSession is not null; }
    }

    public string? EnvironmentId {
        get { lock (_stateLock) return _environmentId; }
    }

    public string? DisplayName {
        get { lock (_stateLock) return _displayName; }
    }

    public string? PromptInstructions {
        get { lock (_stateLock) return _promptInstructions; }
    }

    public string? PromptEmptyHint {
        get { lock (_stateLock) return _promptEmptyHint; }
    }

    public bool HasActiveContext {
        get { lock (_stateLock) return _hasActiveContext; }
    }

    public IReadOnlyList<AgentToolDescriptor> DeclaredTools {
        get { lock (_stateLock) return _declaredTools; }
    }

    public IReadOnlyList<IAgentTool> RemoteTools {
        get { lock (_stateLock) return _remoteTools; }
    }

    public event Action? StateChanged;
    public event Action<EnvironmentSignal>? ContextChanged;
    public event Action? ContextReset;

    public void Start() {
        lock (_lifecycleLock) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) {
                return;
            }

            var listener = new TcpListener(IPAddress.Loopback, _configuredPort);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;

            _listener = listener;
            _hostCts = new CancellationTokenSource();
            _started = true;
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, _hostCts.Token));
            _logger.LogInformation("Remote environment IPC host listening on {Endpoint}.", EndpointUri);
        }
    }

    public async Task<EnvironmentUpdate?> PrepareUpdateAsync(
        bool forceFreshStart,
        string? explicitReason = null,
        CancellationToken cancellationToken = default) {
        EnvSession? session;
        lock (_stateLock) {
            session = _activeSession;
        }

        if (session is null) {
            return null;
        }

        JsonRpcResponse response = await SendRpcAsync(
            session,
            EnvironmentIpcMethods.PrepareUpdate,
            new EnvPrepareUpdateParams(forceFreshStart, explicitReason),
            _prepareUpdateTimeout,
            cancellationToken);

        if (response.Error is not null) {
            throw new InvalidOperationException($"RPC {EnvironmentIpcMethods.PrepareUpdate} failed ({response.Error.Code}): {response.Error.Message}");
        }

        if (!response.Result.HasValue || response.Result.Value.ValueKind == JsonValueKind.Null) {
            return null;
        }

        return response.Result.Value.Deserialize<EnvironmentUpdate>(JsonOptions);
    }

    public async Task<string> InvokeToolAsync(
        string name,
        JsonElement arguments,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        EnvSession? session;
        lock (_stateLock) {
            session = _activeSession;
        }

        if (session is null) {
            throw new InvalidOperationException("No remote environment is connected.");
        }

        JsonElement argsClone = arguments.ValueKind == JsonValueKind.Undefined
            ? AgentToolCall.EmptyArguments()
            : arguments;

        JsonRpcResponse response = await SendRpcAsync(
            session,
            EnvironmentIpcMethods.InvokeTool,
            new EnvInvokeToolParams(name, argsClone),
            _invokeToolTimeout,
            cancellationToken);

        if (response.Error is not null) {
            throw new InvalidOperationException($"Remote tool '{name}' returned error ({response.Error.Code}): {response.Error.Message}");
        }

        if (!response.Result.HasValue || response.Result.Value.ValueKind == JsonValueKind.Null) {
            return string.Empty;
        }

        if (response.Result.Value.ValueKind == JsonValueKind.String) {
            return response.Result.Value.GetString() ?? string.Empty;
        }

        EnvInvokeToolResult? parsed = response.Result.Value.Deserialize<EnvInvokeToolResult>(JsonOptions);
        return parsed?.Output ?? response.Result.Value.GetRawText();
    }

    public async ValueTask DisposeAsync() {
        TcpListener? listener;
        CancellationTokenSource? hostCts;
        Task? acceptTask;
        EnvSession? activeSession;

        lock (_lifecycleLock) {
            if (_disposed) {
                return;
            }

            _disposed = true;
            _started = false;
            listener = _listener;
            _listener = null;
            hostCts = _hostCts;
            _hostCts = null;
            acceptTask = _acceptLoopTask;
            _acceptLoopTask = null;
        }

        lock (_stateLock) {
            activeSession = _activeSession;
            _activeSession = null;
            ClearMetadataLocked();
        }

        try {
            listener?.Stop();
        }
        catch {
            // Ignore shutdown listener exceptions.
        }

        hostCts?.Cancel();
        if (activeSession is not null) {
            await CloseSessionSafeAsync(activeSession, WebSocketCloseStatus.NormalClosure, "Host shutting down");
        }

        if (acceptTask is not null) {
            try {
                await acceptTask;
            }
            catch {
                // Ignore shutdown task exceptions.
            }
        }

        hostCts?.Dispose();
    }

    public void Dispose() {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken hostCt) {
        while (!hostCt.IsCancellationRequested) {
            TcpClient client;
            try {
                client = await listener.AcceptTcpClientAsync(hostCt);
            }
            catch (OperationCanceledException) {
                break;
            }
            catch (ObjectDisposedException) {
                break;
            }
            catch (SocketException) when (hostCt.IsCancellationRequested) {
                break;
            }
            catch (Exception ex) {
                _logger.LogWarning(ex, "Remote environment IPC accept error.");
                continue;
            }

            _ = Task.Run(() => HandleTcpClientAsync(client, hostCt), CancellationToken.None);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient client, CancellationToken hostCt) {
        using (client) {
            client.NoDelay = true;
            NetworkStream netStream = client.GetStream();

            WebSocket? webSocket = null;
            try {
                HandshakeOutcome outcome = await PerformUpgradeHandshakeAsync(netStream, hostCt);
                if (!outcome.Succeeded) {
                    if (!string.IsNullOrEmpty(outcome.ErrorResponse)) {
                        byte[] errBytes = Encoding.ASCII.GetBytes(outcome.ErrorResponse);
                        await netStream.WriteAsync(errBytes, hostCt);
                        await netStream.FlushAsync(hostCt);
                    }

                    return;
                }

                Stream wsStream = outcome.LeftoverBytes.Length > 0
                    ? new PrefixedStream(netStream, outcome.LeftoverBytes)
                    : netStream;

                webSocket = WebSocket.CreateFromStream(wsStream, new WebSocketCreationOptions {
                    IsServer = true,
                    KeepAliveInterval = TimeSpan.FromSeconds(30)
                });
            }
            catch (OperationCanceledException) {
                return;
            }
            catch (Exception ex) {
                _logger.LogDebug(ex, "WebSocket handshake failed.");
                return;
            }

            var session = new EnvSession(webSocket, hostCt);
            AttachNewSession(session);

            try {
                await ReceiveLoopAsync(session);
            }
            finally {
                CleanupSession(session);
            }
        }
    }

    private void AttachNewSession(EnvSession newSession) {
        EnvSession? priorSession;
        bool hadPriorSession;
        bool hadPriorContext;

        lock (_stateLock) {
            priorSession = _activeSession;
            hadPriorSession = priorSession is not null;
            hadPriorContext = _hasActiveContext || (priorSession?.HadActiveContext ?? false);
            _activeSession = newSession;
            ClearMetadataLocked();
        }

        if (priorSession is not null) {
            _ = CloseSessionSafeAsync(priorSession, WebSocketCloseStatus.PolicyViolation, "Superseded by newer environment connection");
        }

        if (hadPriorContext) {
            ContextReset?.Invoke();
        }

        StateChanged?.Invoke();
    }

    private void CleanupSession(EnvSession session) {
        bool wasActive;
        bool hadActiveContext;

        lock (_stateLock) {
            wasActive = ReferenceEquals(_activeSession, session);
            hadActiveContext = wasActive && (_hasActiveContext || session.HadActiveContext);
            if (wasActive) {
                _activeSession = null;
                ClearMetadataLocked();
            }
        }

        session.CancelAndFailPendingRpcs("Environment session disconnected.");
        session.Dispose();

        if (wasActive) {
            if (hadActiveContext) {
                ContextReset?.Invoke();
            }

            StateChanged?.Invoke();
        }
    }

    private async Task ReceiveLoopAsync(EnvSession session) {
        byte[] chunkBuffer = new byte[16 * 1024];
        using var messageBuffer = new MemoryStream();

        try {
            while (!session.SessionToken.IsCancellationRequested
                && session.Socket.State == WebSocketState.Open) {
                messageBuffer.SetLength(0);
                WebSocketReceiveResult result;
                do {
                    result = await session.Socket.ReceiveAsync(chunkBuffer, session.SessionToken);
                    if (result.MessageType == WebSocketMessageType.Close) {
                        if (session.Socket.State == WebSocketState.CloseReceived) {
                            await session.SendLock.WaitAsync(CancellationToken.None);
                            try {
                                await session.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                            }
                            finally {
                                session.SendLock.Release();
                            }
                        }

                        return;
                    }

                    if (messageBuffer.Length + result.Count > MaxMessageBytes) {
                        await session.SendLock.WaitAsync(CancellationToken.None);
                        try {
                            await session.Socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Message exceeds 8 MB limit", CancellationToken.None);
                        }
                        finally {
                            session.SendLock.Release();
                        }

                        return;
                    }

                    if (result.Count > 0) {
                        messageBuffer.Write(chunkBuffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || messageBuffer.Length == 0) {
                    continue;
                }

                string json = Encoding.UTF8.GetString(messageBuffer.GetBuffer(), 0, (int)messageBuffer.Length);
                await HandleIncomingJsonAsync(session, json);
            }
        }
        catch (OperationCanceledException) {
            // Expected on host shutdown or session superseding.
        }
        catch (WebSocketException) {
            // Remote socket aborted or dropped.
        }
        catch (IOException) {
            // Underlying stream closed.
        }
        catch (Exception ex) {
            _logger.LogWarning(ex, "Remote environment receive loop ended with unexpected error.");
        }
    }

    private async Task HandleIncomingJsonAsync(EnvSession session, string json) {
        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex) {
            _logger.LogDebug(ex, "Ignoring invalid JSON-RPC payload.");
            return;
        }

        using (doc) {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                return;
            }

            if (root.TryGetProperty("method", out JsonElement methodProp) && methodProp.ValueKind == JsonValueKind.String) {
                string method = methodProp.GetString() ?? string.Empty;
                JsonElement? id = root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind != JsonValueKind.Undefined
                    ? idEl.Clone()
                    : null;
                JsonElement? @params = root.TryGetProperty("params", out JsonElement paramsEl) && paramsEl.ValueKind != JsonValueKind.Undefined
                    ? paramsEl.Clone()
                    : null;

                await HandleIncomingMethodAsync(session, method, id, @params);
                return;
            }

            if (root.TryGetProperty("id", out JsonElement respIdEl) && respIdEl.ValueKind != JsonValueKind.Undefined) {
                JsonRpcResponse? response = root.Deserialize<JsonRpcResponse>(JsonOptions);
                if (response is not null && TryGetIdKey(respIdEl, out string key)) {
                    session.CompletePendingRpc(key, response);
                }
            }
        }
    }

    private async Task HandleIncomingMethodAsync(EnvSession session, string method, JsonElement? id, JsonElement? @params) {
        switch (method) {
            case EnvironmentIpcMethods.Hello: {
                EnvHelloParams? hello = @params?.Deserialize<EnvHelloParams>(JsonOptions);
                if (hello is null) {
                    if (id.HasValue) {
                        await SendErrorAsync(session, id.Value, JsonRpcErrorCodes.InvalidParams, "Invalid env.hello params.");
                    }
                    return;
                }

                List<AgentToolDescriptor> descriptors = hello.Tools is { Count: > 0 }
                    ? [.. hello.Tools.Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Name))]
                    : [];
                List<IAgentTool> proxies = [.. descriptors.Select(d => (IAgentTool)new RemoteAgentToolProxy(d, this))];

                bool applied;
                lock (_stateLock) {
                    applied = ReferenceEquals(_activeSession, session);
                    if (applied) {
                        _environmentId = hello.EnvId;
                        _displayName = hello.DisplayName;
                        _promptInstructions = hello.PromptInstructions;
                        _promptEmptyHint = hello.PromptEmptyHint;
                        _hasActiveContext = hello.HasActiveContext;
                        _declaredTools = descriptors;
                        _remoteTools = proxies;
                        session.HadActiveContext = hello.HasActiveContext;
                    }
                }

                if (id.HasValue) {
                    await SendResultAsync(session, id.Value, new { ok = true });
                }

                if (applied) {
                    _logger.LogInformation("Connected environment: {DisplayName} ({EnvId}) with {ToolCount} tool(s).",
                        hello.DisplayName, hello.EnvId, proxies.Count);
                    StateChanged?.Invoke();
                }

                break;
            }

            case EnvironmentIpcMethods.ContextChanged: {
                EnvContextChangedParams? changed = @params?.Deserialize<EnvContextChangedParams>(JsonOptions);
                if (changed is null) {
                    if (id.HasValue) {
                        await SendErrorAsync(session, id.Value, JsonRpcErrorCodes.InvalidParams, "Invalid env.context_changed params.");
                    }
                    return;
                }

                bool applied;
                lock (_stateLock) {
                    applied = ReferenceEquals(_activeSession, session);
                    if (applied) {
                        _hasActiveContext = true;
                        session.HadActiveContext = true;
                    }
                }

                if (id.HasValue) {
                    await SendResultAsync(session, id.Value, new { ok = true });
                }

                if (applied) {
                    ContextChanged?.Invoke(new EnvironmentSignal(
                        changed.SourceId,
                        changed.LocationLabel,
                        changed.StartsNewContext,
                        changed.IsExplicitJump,
                        changed.DebounceMs,
                        changed.FreshStartReason));
                }

                break;
            }

            case EnvironmentIpcMethods.ContextReset: {
                bool applied;
                bool hadActiveContext;
                lock (_stateLock) {
                    applied = ReferenceEquals(_activeSession, session);
                    hadActiveContext = applied && _hasActiveContext;
                    if (applied) {
                        _hasActiveContext = false;
                        session.HadActiveContext = false;
                    }
                }

                if (id.HasValue) {
                    await SendResultAsync(session, id.Value, new { ok = true });
                }

                if (applied) {
                    ContextReset?.Invoke();
                    if (hadActiveContext) {
                        StateChanged?.Invoke();
                    }
                }

                break;
            }

            default:
                if (id.HasValue) {
                    await SendErrorAsync(session, id.Value, JsonRpcErrorCodes.MethodNotFound, $"Unknown method '{method}'.");
                }
                break;
        }
    }

    private async Task<JsonRpcResponse> SendRpcAsync(
        EnvSession session,
        string method,
        object parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken) {
        string idText = Interlocked.Increment(ref _nextRpcId).ToString();
        JsonElement idElement = JsonSerializer.SerializeToElement(idText, JsonOptions);
        JsonElement paramsElement = JsonSerializer.SerializeToElement(parameters, JsonOptions);

        var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!session.TryRegisterPendingRpc(idText, tcs)) {
            throw new IOException("Environment session is closed.");
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            session.SessionToken,
            timeoutCts.Token);

        using CancellationTokenRegistration registration = linkedCts.Token.Register(() => {
            if (cancellationToken.IsCancellationRequested) {
                tcs.TrySetCanceled(cancellationToken);
            }
            else if (timeoutCts.IsCancellationRequested) {
                tcs.TrySetException(new TimeoutException($"JSON-RPC call '{method}' timed out after {timeout.TotalSeconds:0.#}s."));
            }
            else {
                tcs.TrySetException(new IOException($"JSON-RPC call '{method}' interrupted because environment disconnected."));
            }
        });

        try {
            var request = new JsonRpcRequest {
                Id = idElement,
                Method = method,
                Params = paramsElement
            };

            await SendJsonAsync(session, request, linkedCts.Token);
            return await tcs.Task;
        }
        finally {
            session.RemovePendingRpc(idText);
        }
    }

    private Task SendResultAsync(EnvSession session, JsonElement id, object result) {
        var response = new JsonRpcResponse {
            Id = id,
            Result = JsonSerializer.SerializeToElement(result, JsonOptions)
        };
        return SendJsonAsync(session, response, session.SessionToken);
    }

    private Task SendErrorAsync(EnvSession session, JsonElement id, int code, string message) {
        var response = new JsonRpcResponse {
            Id = id,
            Error = new JsonRpcError(code, message)
        };
        return SendJsonAsync(session, response, session.SessionToken);
    }

    private static async Task SendJsonAsync<T>(EnvSession session, T payload, CancellationToken cancellationToken) {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        await session.SendLock.WaitAsync(cancellationToken);
        try {
            if (session.Socket.State != WebSocketState.Open) {
                throw new IOException("WebSocket is not open.");
            }

            await session.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
        finally {
            session.SendLock.Release();
        }
    }

    private static async Task CloseSessionSafeAsync(EnvSession session, WebSocketCloseStatus status, string reason) {
        session.CancelAndFailPendingRpcs(reason);
        session.CancelSession();

        try {
            if (session.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived) {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await session.SendLock.WaitAsync(closeCts.Token);
                try {
                    if (session.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived) {
                        await session.Socket.CloseOutputAsync(status, reason, closeCts.Token);
                    }
                }
                finally {
                    try {
                        session.SendLock.Release();
                    }
                    catch (ObjectDisposedException) {
                        // Session was already disposed concurrently during cleanup.
                    }
                }
            }
        }
        catch {
            try {
                session.Socket.Abort();
            }
            catch {
                // Ignore abort errors.
            }
        }
    }

    private void ClearMetadataLocked() {
        _environmentId = null;
        _displayName = null;
        _promptInstructions = null;
        _promptEmptyHint = null;
        _hasActiveContext = false;
        _declaredTools = [];
        _remoteTools = [];
    }

    private static bool TryGetIdKey(JsonElement id, out string key) {
        switch (id.ValueKind) {
            case JsonValueKind.String:
                key = id.GetString() ?? string.Empty;
                return key.Length > 0;
            case JsonValueKind.Number:
                key = id.GetRawText();
                return key.Length > 0;
            default:
                key = string.Empty;
                return false;
        }
    }

    private static async Task<HandshakeOutcome> PerformUpgradeHandshakeAsync(NetworkStream stream, CancellationToken hostCt) {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        handshakeCts.CancelAfter(HandshakeTimeout);

        byte[] buffer = new byte[MaxHandshakeHeaderBytes];
        int totalRead = 0;
        int headerEndIndex = -1;

        while (totalRead < buffer.Length) {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), handshakeCts.Token);
            if (read == 0) {
                return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
            }

            totalRead += read;
            headerEndIndex = FindHeaderTerminator(buffer.AsSpan(0, totalRead));
            if (headerEndIndex >= 0) {
                break;
            }
        }

        if (headerEndIndex < 0) {
            return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        }

        string headerText = Encoding.ASCII.GetString(buffer, 0, headerEndIndex);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) {
            return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        }

        string[] requestParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestParts.Length < 3 || !string.Equals(requestParts[0], "GET", StringComparison.OrdinalIgnoreCase)) {
            return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        }

        string rawTarget = requestParts[1];
        int queryIdx = rawTarget.IndexOf('?');
        string path = queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget;
        if (path.Length > 1 && path.EndsWith('/')) {
            path = path[..^1];
        }

        if (!string.Equals(path, WebSocketPath, StringComparison.OrdinalIgnoreCase)) {
            return HandshakeOutcome.Fail("HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++) {
            string line = lines[i];
            if (line.Length == 0) {
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0) {
                return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
            }

            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out string? existing)
                ? $"{existing}, {value}"
                : value;
        }

        if (!headers.TryGetValue("Upgrade", out string? upgrade)
            || !string.Equals(upgrade.Trim(), "websocket", StringComparison.OrdinalIgnoreCase)) {
            return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        }

        if (!headers.TryGetValue("Connection", out string? connection)
            || !connection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(token => string.Equals(token, "Upgrade", StringComparison.OrdinalIgnoreCase))) {
            return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        }

        if (!headers.TryGetValue("Sec-WebSocket-Version", out string? version)
            || !string.Equals(version.Trim(), "13", StringComparison.Ordinal)) {
            return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        }

        if (!headers.TryGetValue("Sec-WebSocket-Key", out string? key)
            || string.IsNullOrWhiteSpace(key)) {
            return HandshakeOutcome.Fail("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
        }

        byte[] acceptHash = SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid));
        string acceptValue = Convert.ToBase64String(acceptHash);

        string response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {acceptValue}\r\n\r\n";

        byte[] responseBytes = Encoding.ASCII.GetBytes(response);
        await stream.WriteAsync(responseBytes, handshakeCts.Token);
        await stream.FlushAsync(handshakeCts.Token);

        int bodyStart = headerEndIndex + 4;
        ReadOnlyMemory<byte> leftover = totalRead > bodyStart
            ? buffer.AsMemory(bodyStart, totalRead - bodyStart).ToArray()
            : ReadOnlyMemory<byte>.Empty;

        return HandshakeOutcome.Success(leftover);
    }

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span) {
        for (int i = 0; i <= span.Length - 4; i++) {
            if (span[i] == (byte)'\r'
                && span[i + 1] == (byte)'\n'
                && span[i + 2] == (byte)'\r'
                && span[i + 3] == (byte)'\n') {
                return i;
            }
        }

        return -1;
    }

    private readonly record struct HandshakeOutcome(bool Succeeded, ReadOnlyMemory<byte> LeftoverBytes, string? ErrorResponse) {
        public static HandshakeOutcome Success(ReadOnlyMemory<byte> leftover) => new(true, leftover, null);
        public static HandshakeOutcome Fail(string errorResponse) => new(false, ReadOnlyMemory<byte>.Empty, errorResponse);
    }

    private sealed class EnvSession : IDisposable {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcResponse>> _pendingRpcs = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _sessionCts;
        private int _closed;
        private int _disposed;

        public EnvSession(WebSocket socket, CancellationToken hostToken) {
            Socket = socket;
            _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        }

        public WebSocket Socket { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public CancellationToken SessionToken => _sessionCts.Token;
        public bool HadActiveContext { get; set; }

        public bool TryRegisterPendingRpc(string id, TaskCompletionSource<JsonRpcResponse> tcs) {
            if (Volatile.Read(ref _closed) != 0 || _sessionCts.IsCancellationRequested) {
                return false;
            }

            return _pendingRpcs.TryAdd(id, tcs);
        }

        public void RemovePendingRpc(string id) => _pendingRpcs.TryRemove(id, out _);

        public void CompletePendingRpc(string id, JsonRpcResponse response) {
            if (_pendingRpcs.TryRemove(id, out TaskCompletionSource<JsonRpcResponse>? tcs)) {
                tcs.TrySetResult(response);
            }
        }

        public void CancelSession() {
            try {
                _sessionCts.Cancel();
            }
            catch (ObjectDisposedException) {
                // Already disposed.
            }
        }

        public void CancelAndFailPendingRpcs(string reason) {
            Interlocked.Exchange(ref _closed, 1);
            foreach (KeyValuePair<string, TaskCompletionSource<JsonRpcResponse>> kvp in _pendingRpcs) {
                if (_pendingRpcs.TryRemove(kvp.Key, out TaskCompletionSource<JsonRpcResponse>? tcs)) {
                    tcs.TrySetException(new IOException(reason));
                }
            }
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) {
                return;
            }

            CancelSession();
            Socket.Dispose();
            SendLock.Dispose();
            _sessionCts.Dispose();
        }
    }

    private sealed class PrefixedStream : Stream {
        private readonly Stream _inner;
        private readonly ReadOnlyMemory<byte> _prefix;
        private int _prefixOffset;

        public PrefixedStream(Stream inner, ReadOnlyMemory<byte> prefix) {
            _inner = inner;
            _prefix = prefix;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) {
            if (_prefixOffset < _prefix.Length) {
                int toCopy = Math.Min(count, _prefix.Length - _prefixOffset);
                _prefix.Slice(_prefixOffset, toCopy).Span.CopyTo(buffer.AsSpan(offset, toCopy));
                _prefixOffset += toCopy;
                return toCopy;
            }

            return _inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            if (_prefixOffset < _prefix.Length) {
                int toCopy = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
                _prefix.Slice(_prefixOffset, toCopy).Span.CopyTo(buffer.Span);
                _prefixOffset += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            return _inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing) {
            if (disposing) {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync() {
            await _inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
