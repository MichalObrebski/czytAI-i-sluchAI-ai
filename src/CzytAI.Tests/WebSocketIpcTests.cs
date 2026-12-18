using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CzytAI.Contracts.Agents;
using CzytAI.Contracts.Environment;
using CzytAI.Contracts.Ipc;
using CzytAI.Core.Ipc;
using CzytAI.PdfReader.Ipc;
using CzytAI.PdfReader.Models;
using CzytAI.PdfReader.Services;
using CzytAI.PdfReader.Tools;
using Xunit;

namespace CzytAI.Tests;

public sealed class WebSocketIpcTests {
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) {
        PropertyNameCaseInsensitive = true
    };

    [Theory]
    [InlineData(null, 17420)]
    [InlineData("", 17420)]
    [InlineData("not-a-number", 17420)]
    [InlineData("0", 17420)]
    [InlineData("-1", 17420)]
    [InlineData("65536", 17420)]
    [InlineData(" 18500 ", 18500)]
    public void PortParsing_FallsBackDefensivelyTo17420(string? raw, int expected) {
        Assert.Equal(expected, RemoteEnvironmentHost.ResolvePortFromEnvironment(raw ?? string.Empty));
        Assert.Equal(expected, WebSocketEnvironmentClient.ParsePort(raw));
    }

    [Fact]
    public void ClientDefaultReconnectDelays_Are1s2s4s5s() {
        Assert.Equal(
            [
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(4),
                TimeSpan.FromSeconds(5)
            ],
            WebSocketEnvironmentClient.DefaultReconnectDelays);
    }

    [Fact]
    public async Task HostHandshake_ValidatesMethodPathHeadersAndHandlesPipelinedHelloFrame() {
        await using var host = new RemoteEnvironmentHost(0);
        host.Start();
        Assert.InRange(host.Port, 1, 65535);
        Assert.Equal($"ws://127.0.0.1:{host.Port}/env", host.EndpointUri.ToString());

        // 1. Invalid path -> 404 Not Found
        using (var tcp = new TcpClient()) {
            await tcp.ConnectAsync("127.0.0.1", host.Port);
            NetworkStream stream = tcp.GetStream();
            string req = "GET /wrong HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
            string resp = await ReadHttpHeaderAsync(stream);
            Assert.StartsWith("HTTP/1.1 404", resp, StringComparison.Ordinal);
        }

        // 2. Missing Upgrade / wrong version -> 400 Bad Request
        using (var tcp = new TcpClient()) {
            await tcp.ConnectAsync("127.0.0.1", host.Port);
            NetworkStream stream = tcp.GetStream();
            string req = "GET /env HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 12\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
            string resp = await ReadHttpHeaderAsync(stream);
            Assert.StartsWith("HTTP/1.1 400", resp, StringComparison.Ordinal);
        }

        // 3. Pipelined env.hello WebSocket frame sent in the same TCP write as HTTP upgrade
        var helloSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.StateChanged += () => {
            if (host.EnvironmentId == "pipelined-env") {
                helloSeen.TrySetResult();
            }
        };

        using (var tcp = new TcpClient()) {
            await tcp.ConnectAsync("127.0.0.1", host.Port);
            NetworkStream stream = tcp.GetStream();

            string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            string upgradeReq =
                $"GET /env HTTP/1.1\r\nHost: 127.0.0.1:{host.Port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\n\r\n";

            string helloJson = JsonSerializer.Serialize(new JsonRpcNotification {
                Method = EnvironmentIpcMethods.Hello,
                Params = JsonSerializer.SerializeToElement(new EnvHelloParams(
                    "pipelined-env",
                    "Pipelined Env",
                    "Instr",
                    "Empty",
                    HasActiveContext: false,
                    Tools: []), JsonOptions)
            }, JsonOptions);

            byte[] reqBytes = Encoding.ASCII.GetBytes(upgradeReq);
            byte[] frameBytes = BuildMaskedClientTextFrame(helloJson);
            byte[] combined = new byte[reqBytes.Length + frameBytes.Length];
            Buffer.BlockCopy(reqBytes, 0, combined, 0, reqBytes.Length);
            Buffer.BlockCopy(frameBytes, 0, combined, reqBytes.Length, frameBytes.Length);

            await stream.WriteAsync(combined);
            string resp = await ReadHttpHeaderAsync(stream);
            Assert.StartsWith("HTTP/1.1 101 Switching Protocols", resp, StringComparison.Ordinal);

            await TestWaiter.WithTimeoutAsync(helloSeen.Task);
            Assert.True(host.IsConnected);
            Assert.Equal("Pipelined Env", host.DisplayName);
        }
    }

    [Fact]
    public async Task FiveMethodContract_SupportsHelloWithAndWithoutId_ContextEvents_PrepareUpdate_AndInvokeTool() {
        await using var host = new RemoteEnvironmentHost(
            0,
            prepareUpdateTimeout: TimeSpan.FromMilliseconds(150),
            invokeToolTimeout: TimeSpan.FromMilliseconds(150));
        host.Start();

        var helloApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contextChangedTcs = new TaskCompletionSource<EnvironmentSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contextResetTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        host.StateChanged += () => {
            if (host.EnvironmentId == "test-env") {
                helloApplied.TrySetResult();
            }
        };
        host.ContextChanged += sig => contextChangedTcs.TrySetResult(sig);
        host.ContextReset += () => contextResetTcs.TrySetResult();

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(host.EndpointUri, CancellationToken.None);

        // 1. env.hello WITH id -> expects JSON-RPC { ok: true } reply + metadata populated
        using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"page":{"type":"integer"}}}""");
        var helloParams = new EnvHelloParams(
            "test-env",
            "Test Env",
            "Test instructions",
            "Empty hint",
            HasActiveContext: true,
            Tools: [new AgentToolDescriptor("read_test", "Reads test data", schemaDoc.RootElement.Clone())]);

        await SendJsonAsync(ws, new JsonRpcRequest {
            Id = JsonSerializer.SerializeToElement("hello-1", JsonOptions),
            Method = EnvironmentIpcMethods.Hello,
            Params = JsonSerializer.SerializeToElement(helloParams, JsonOptions)
        });

        JsonDocument helloReply = await ReceiveJsonAsync(ws);
        using (helloReply) {
            Assert.Equal("hello-1", helloReply.RootElement.GetProperty("id").GetString());
            Assert.True(helloReply.RootElement.GetProperty("result").GetProperty("ok").GetBoolean());
        }

        await TestWaiter.WithTimeoutAsync(helloApplied.Task);
        Assert.True(host.IsConnected);
        Assert.Equal("Test Env", host.DisplayName);
        Assert.Equal("Test instructions", host.PromptInstructions);
        Assert.Equal("Empty hint", host.PromptEmptyHint);
        Assert.True(host.HasActiveContext);
        Assert.Single(host.DeclaredTools);
        IAgentTool proxy = Assert.Single(host.RemoteTools);
        Assert.Equal("read_test", proxy.Name);

        // 2. env.context_changed notification
        await SendJsonAsync(ws, new JsonRpcNotification {
            Method = EnvironmentIpcMethods.ContextChanged,
            Params = JsonSerializer.SerializeToElement(new EnvContextChangedParams(
                "source-1", "p. 5", StartsNewContext: true, IsExplicitJump: true, DebounceMs: 100, FreshStartReason: "Jump"), JsonOptions)
        });

        EnvironmentSignal receivedSignal = await TestWaiter.WithTimeoutAsync(contextChangedTcs.Task);
        Assert.Equal("source-1", receivedSignal.SourceId);
        Assert.Equal("p. 5", receivedSignal.LocationLabel);
        Assert.True(receivedSignal.StartsNewContext);
        Assert.True(receivedSignal.IsExplicitJump);
        Assert.Equal(100, receivedSignal.DebounceMs);
        Assert.Equal("Jump", receivedSignal.FreshStartReason);

        // 3. env.prepare_update RPC (Agent -> Env) with numeric/string ID round-trip
        var prepareTask = host.PrepareUpdateAsync(forceFreshStart: true, explicitReason: "Manual");
        JsonDocument prepareReq = await ReceiveJsonAsync(ws);
        using (prepareReq) {
            Assert.Equal(EnvironmentIpcMethods.PrepareUpdate, prepareReq.RootElement.GetProperty("method").GetString());
            JsonElement reqId = prepareReq.RootElement.GetProperty("id");

            var update = new EnvironmentUpdate(
                EnvironmentUpdateKind.FreshStart,
                "Manual",
                "p. 5",
                "p. 5-7",
                "p. 5-7",
                3,
                true,
                true,
                "Extracted chapter text");

            await SendJsonAsync(ws, new JsonRpcResponse {
                Id = reqId.Clone(),
                Result = JsonSerializer.SerializeToElement(update, JsonOptions)
            });
        }

        EnvironmentUpdate? prepared = await TestWaiter.WithTimeoutAsync(prepareTask);
        Assert.NotNull(prepared);
        Assert.Equal(EnvironmentUpdateKind.FreshStart, prepared.Kind);
        Assert.Equal("Extracted chapter text", prepared.ContentText);

        // 4. env.invoke_tool RPC via RemoteAgentToolProxy (success)
        Task<string> invokeTask = proxy.ExecuteAsync(JsonDocument.Parse("""{"page":5}""").RootElement, CancellationToken.None);
        JsonDocument invokeReq = await ReceiveJsonAsync(ws);
        using (invokeReq) {
            Assert.Equal(EnvironmentIpcMethods.InvokeTool, invokeReq.RootElement.GetProperty("method").GetString());
            JsonElement reqId = invokeReq.RootElement.GetProperty("id");
            await SendJsonAsync(ws, new JsonRpcResponse {
                Id = reqId.Clone(),
                Result = JsonSerializer.SerializeToElement(new EnvInvokeToolResult("Page 5 contents"), JsonOptions)
            });
        }

        Assert.Equal("Page 5 contents", await TestWaiter.WithTimeoutAsync(invokeTask));

        // 5. env.invoke_tool JSON-RPC error -> RemoteAgentToolProxy degrades to error string
        Task<string> invokeErrTask = proxy.ExecuteAsync(AgentToolCall.EmptyArguments(), CancellationToken.None);
        JsonDocument invokeErrReq = await ReceiveJsonAsync(ws);
        using (invokeErrReq) {
            await SendJsonAsync(ws, new JsonRpcResponse {
                Id = invokeErrReq.RootElement.GetProperty("id").Clone(),
                Error = new JsonRpcError(JsonRpcErrorCodes.ToolExecutionError, "Boom")
            });
        }

        string errOutput = await TestWaiter.WithTimeoutAsync(invokeErrTask);
        Assert.Contains("failed", errOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Boom", errOutput);

        // 6. env.invoke_tool RPC timeout -> RemoteAgentToolProxy returns non-throwing error string
        Task<string> timeoutTask = proxy.ExecuteAsync(AgentToolCall.EmptyArguments(), CancellationToken.None);
        _ = await ReceiveJsonAsync(ws); // consume request without replying
        string timeoutOutput = await TestWaiter.WithTimeoutAsync(timeoutTask);
        Assert.Contains("Error:", timeoutOutput);

        // 7. Caller cancellation propagates OperationCanceledException
        using var callerCts = new CancellationTokenSource();
        Task<string> cancelTask = proxy.ExecuteAsync(AgentToolCall.EmptyArguments(), callerCts.Token);
        _ = await ReceiveJsonAsync(ws);
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);

        // 8. env.context_reset notification
        await SendJsonAsync(ws, new JsonRpcNotification {
            Method = EnvironmentIpcMethods.ContextReset,
            Params = JsonSerializer.SerializeToElement(new EnvContextResetParams("Closed"), JsonOptions)
        });
        await TestWaiter.WithTimeoutAsync(contextResetTcs.Task);
        Assert.False(host.HasActiveContext);
    }

    [Fact]
    public async Task LatestWins_SupersedesFirstClientAndIgnoresOldSocketClose() {
        await using var host = new RemoteEnvironmentHost(0);
        host.Start();

        int resetCount = 0;
        host.ContextReset += () => Interlocked.Increment(ref resetCount);

        // Client A connects and announces active context
        using var clientA = new ClientWebSocket();
        await clientA.ConnectAsync(host.EndpointUri, CancellationToken.None);
        await SendJsonAsync(clientA, new JsonRpcNotification {
            Method = EnvironmentIpcMethods.Hello,
            Params = JsonSerializer.SerializeToElement(new EnvHelloParams(
                "env-a", "Env A", "Instr A", "Hint A", HasActiveContext: true, Tools: []), JsonOptions)
        });

        await TestWaiter.WaitUntilAsync(() => host.EnvironmentId == "env-a" && host.HasActiveContext);

        // Client B connects -> supersedes Client A, clears prior context/metadata, fires ContextReset once
        using var clientB = new ClientWebSocket();
        await clientB.ConnectAsync(host.EndpointUri, CancellationToken.None);
        await TestWaiter.WaitUntilAsync(() => Volatile.Read(ref resetCount) == 1 && host.EnvironmentId is null);

        // Client B sends env.hello
        await SendJsonAsync(clientB, new JsonRpcNotification {
            Method = EnvironmentIpcMethods.Hello,
            Params = JsonSerializer.SerializeToElement(new EnvHelloParams(
                "env-b", "Env B", "Instr B", "Hint B", HasActiveContext: true, Tools: []), JsonOptions)
        });
        await TestWaiter.WaitUntilAsync(() => host.EnvironmentId == "env-b" && host.HasActiveContext);

        // Client A should observe closure; closing/disposing Client A must NOT clear Client B or fire ContextReset
        byte[] drain = new byte[256];
        try {
            await clientA.ReceiveAsync(drain, new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);
        }
        catch {
            // Expected close/abort
        }
        clientA.Dispose();

        // Give host receive cleanup a moment if any, and assert B remains intact
        await Task.Delay(50);
        Assert.True(host.IsConnected);
        Assert.Equal("env-b", host.EnvironmentId);
        Assert.True(host.HasActiveContext);
        Assert.Equal(1, Volatile.Read(ref resetCount));
    }

    [Fact]
    public async Task IndependentLaunchAndAutoReconnect_ClientConnectsWhenHostStartsAndResyncsOnHostRestart() {
        using var temp = new TempDirectoryScope();
        string pdfPath = MinimalPdfFactory.WritePdf(
            temp.FilePath("book.pdf"),
            "Chapter 1: Into the misty mountains.",
            "Chapter 2: Fires in the valley.",
            "Chapter 3: Dawn at the pass.");

        using var pdfService = new PdfDocumentService();
        var openResult = pdfService.Open(pdfPath);
        Assert.Equal(PdfOpenStatus.Success, openResult.Status);

        var readingContext = new PdfReadingContext(pdfService, initialWindowSize: 3);
        readingContext.NotifyDocumentLoaded(pdfPath, pdfService.PageCount, 0, "Test Book", "Author");
        var readTool = new ReadPdfPagesTool(readingContext);
        using var pdfEnv = new PdfReaderEnvironment(readingContext, readTool);

        int port = TestPortAllocator.ReserveUnusedLoopbackPort();
        await using var client = new WebSocketEnvironmentClient(
            pdfEnv,
            port,
            reconnectDelays: [TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(80)]);

        // Start client BEFORE host is listening
        client.Start();
        Assert.False(client.IsConnected);

        // Start Host 1 on that port
        var host1 = new RemoteEnvironmentHost(port);
        var host1Signal = new TaskCompletionSource<EnvironmentSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        host1.ContextChanged += sig => host1Signal.TrySetResult(sig);
        host1.Start();

        try {
            await TestWaiter.WaitUntilAsync(
                () => client.IsConnected && host1.IsConnected && host1.EnvironmentId == PdfReaderEnvironment.DefaultEnvironmentId && host1.RemoteTools.Count == 1,
                TimeSpan.FromSeconds(5),
                "Client failed to connect and send env.hello to Host 1.");

            EnvironmentSignal sig1 = await TestWaiter.WithTimeoutAsync(host1Signal.Task);
            Assert.True(sig1.StartsNewContext);
            Assert.Equal("p. 1", sig1.LocationLabel);

            // End-to-end env.prepare_update + env.invoke_tool over real WebSocket IPC
            EnvironmentUpdate? update = await host1.PrepareUpdateAsync(forceFreshStart: sig1.StartsNewContext, sig1.FreshStartReason);
            Assert.NotNull(update);
            Assert.Equal(EnvironmentUpdateKind.FreshStart, update.Kind);
            Assert.Contains("Into the misty mountains", update.ContentText);

            IAgentTool remoteReadTool = Assert.Single(host1.RemoteTools);
            string toolOutput = await remoteReadTool.ExecuteAsync(
                JsonDocument.Parse("""{"start_page":2,"page_count":2}""").RootElement,
                CancellationToken.None);
            Assert.Contains("Fires in the valley", toolOutput);
            Assert.Contains("Dawn at the pass", toolOutput);
        }
        finally {
            await host1.DisposeAsync();
        }

        // Wait until client notices disconnect
        await TestWaiter.WaitUntilAsync(() => !client.IsConnected, TimeSpan.FromSeconds(5), "Client did not detect Host 1 shutdown.");

        // Start Host 2 on the same port -> client must auto-reconnect and re-announce env.hello + active context
        await using var host2 = new RemoteEnvironmentHost(port);
        var host2Signal = new TaskCompletionSource<EnvironmentSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        host2.ContextChanged += sig => host2Signal.TrySetResult(sig);
        host2.Start();

        await TestWaiter.WaitUntilAsync(
            () => client.IsConnected && host2.IsConnected && host2.EnvironmentId == PdfReaderEnvironment.DefaultEnvironmentId,
            TimeSpan.FromSeconds(5),
            "Client failed to auto-reconnect to Host 2.");

        EnvironmentSignal sig2 = await TestWaiter.WithTimeoutAsync(host2Signal.Task);
        Assert.True(sig2.StartsNewContext);
    }

    private static async Task<string> ReadHttpHeaderAsync(NetworkStream stream) {
        byte[] buf = new byte[4096];
        int total = 0;
        while (total < buf.Length) {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total));
            if (n == 0) {
                break;
            }
            total += n;
            string text = Encoding.ASCII.GetString(buf, 0, total);
            int idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx >= 0) {
                return text[..idx];
            }
        }
        return Encoding.ASCII.GetString(buf, 0, total);
    }

    private static byte[] BuildMaskedClientTextFrame(string text) {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        byte[] mask = [0x12, 0x34, 0x56, 0x78];

        using var ms = new MemoryStream();
        ms.WriteByte(0x81); // FIN + Text
        if (payload.Length < 126) {
            ms.WriteByte((byte)(0x80 | payload.Length));
        }
        else {
            ms.WriteByte(0x80 | 126);
            ms.WriteByte((byte)(payload.Length >> 8));
            ms.WriteByte((byte)(payload.Length & 0xFF));
        }

        ms.Write(mask, 0, 4);
        for (int i = 0; i < payload.Length; i++) {
            ms.WriteByte((byte)(payload[i] ^ mask[i % 4]));
        }

        return ms.ToArray();
    }

    private static async Task SendJsonAsync<T>(ClientWebSocket ws, T payload) {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket ws) {
        byte[] buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true) {
            WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, CancellationToken.None);
            if (result.Count > 0) {
                ms.Write(buffer, 0, result.Count);
            }
            if (result.EndOfMessage) {
                break;
            }
        }

        return JsonDocument.Parse(ms.ToArray());
    }
}
