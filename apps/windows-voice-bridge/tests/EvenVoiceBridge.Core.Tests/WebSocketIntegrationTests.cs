using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Core.Tests;

public sealed class WebSocketIntegrationTests
{
    [Fact]
    public async Task Local_client_authenticates_sends_states_final_and_ping()
    {
        var port = FreePort();
        var state = new BridgeStateStore();
        var logger = new MemoryBridgeLogger();
        var processor = new ProtocolV1Processor(
            "test-only-paired-token-000000000001",
            new PairingCodeService(),
            state,
            logger,
            focusedInput: new AcceptingFocusedInput());
        await using var server = new BridgeWebSocketServer(processor, state, logger, new BridgeServerOptions(
            Port: port,
            ListenAddresses: [IPAddress.Loopback],
            MaxConnections: 1,
            MaxMessageBytes: 65_536,
            HeartbeatInterval: TimeSpan.FromMinutes(1),
            PongTimeout: TimeSpan.FromSeconds(5),
            MaxMissedHeartbeats: 3));
        await server.StartAsync();

        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/voice-bridge/v1"), CancellationToken.None);
        var session = "10000000-0000-4000-8000-000000000001";
        await Send(client, Envelope(session, 1, "auth", new { method = "paired-token", token = "test-only-paired-token-000000000001" }));
        using var authAck = await Receive(client);
        Assert.Equal("ack", authAck.RootElement.GetProperty("type").GetString());
        Assert.EndsWith("Z", authAck.RootElement.GetProperty("sentAt").GetString(), StringComparison.Ordinal);
        await Send(client, Envelope(session, 2, "recording.started", new { utteranceId = Id(50), startedAt = "2026-08-13T02:00:01.000Z" }));
        Assert.Equal("ack", (await Receive(client)).RootElement.GetProperty("type").GetString());
        await Send(client, Envelope(session, 3, "recording.stopped", new { utteranceId = Id(50), stoppedAt = "2026-08-13T02:00:03.000Z", reason = "released" }));
        Assert.Equal("ack", (await Receive(client)).RootElement.GetProperty("type").GetString());
        await Send(client, Envelope(session, 4, "stt.partial", new { utteranceId = Id(50), text = "preview", language = "en-US", revision = 1 }));
        Assert.Equal("ack", (await Receive(client)).RootElement.GetProperty("type").GetString());
        await Send(client, Envelope(session, 5, "text.final", new { utteranceId = Id(50), text = "final only", language = "en-US" }));
        var finalAck = await Receive(client);
        Assert.Equal("text_inserted", finalAck.RootElement.GetProperty("payload").GetProperty("effect").GetString());
        Assert.Equal(BridgeStatus.FinalTextReceived, state.Current.Status);
        await Send(client, Envelope(session, 6, "ping", new { pingId = Id(60) }));
        Assert.Equal("pong", (await Receive(client)).RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Server_limits_connections_and_times_out_unauthenticated_clients()
    {
        var port = FreePort();
        var state = new BridgeStateStore();
        var logger = new MemoryBridgeLogger();
        var processor = new ProtocolV1Processor("test-only-paired-token-000000000001", new PairingCodeService(), state, logger);
        await using var server = new BridgeWebSocketServer(processor, state, logger, new BridgeServerOptions(
            Port: port,
            ListenAddresses: [IPAddress.Loopback],
            MaxConnections: 1,
            AuthenticationTimeout: TimeSpan.FromMilliseconds(250)));
        await server.StartAsync();

        using var first = new ClientWebSocket();
        await first.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/voice-bridge/v1"), CancellationToken.None);
        using var second = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() =>
            second.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/voice-bridge/v1"), CancellationToken.None));

        using var error = await Receive(first);
        Assert.Equal("UNAUTHORIZED", error.RootElement.GetProperty("payload").GetProperty("code").GetString());
        var closeBuffer = new byte[512];
        var close = await first.ReceiveAsync(closeBuffer, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.False(state.Current.PhoneConnected);
    }

    [Fact]
    public async Task Server_emits_protocol_ping_and_accepts_matching_pong()
    {
        var port = FreePort();
        var state = new BridgeStateStore();
        var logger = new MemoryBridgeLogger();
        var processor = new ProtocolV1Processor("test-only-paired-token-000000000001", new PairingCodeService(), state, logger);
        await using var server = new BridgeWebSocketServer(processor, state, logger, new BridgeServerOptions(
            Port: port,
            ListenAddresses: [IPAddress.Loopback],
            HeartbeatInterval: TimeSpan.FromMilliseconds(100),
            PongTimeout: TimeSpan.FromMilliseconds(50),
            MaxMissedHeartbeats: 2));
        await server.StartAsync();
        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/voice-bridge/v1"), CancellationToken.None);
        var session = Id(800);
        await Send(client, Envelope(session, 1, "auth", new { method = "paired-token", token = "test-only-paired-token-000000000001" }));
        using var authAck = await Receive(client);
        using var ping = await Receive(client);
        Assert.Equal("ping", ping.RootElement.GetProperty("type").GetString());
        var pingId = ping.RootElement.GetProperty("payload").GetProperty("pingId").GetGuid();
        var pingMessageId = ping.RootElement.GetProperty("messageId").GetGuid();

        await Send(client, Envelope(session, 2, "pong", new { pingId, pingMessageId }));
        await Task.Delay(25);
        Assert.NotNull(state.Current.LastHeartbeatUtc);
    }

    [Fact]
    public async Task Rejected_final_returns_a_specific_safe_reason_without_echoing_transcript()
    {
        var port = FreePort();
        var state = new BridgeStateStore();
        var logger = new MemoryBridgeLogger();
        var input = new RejectingInput();
        var processor = new ProtocolV1Processor(
            "test-only-paired-token-000000000001",
            new PairingCodeService(),
            state,
            logger,
            focusedInput: input);
        await using var server = new BridgeWebSocketServer(processor, state, logger, new BridgeServerOptions(
            Port: port,
            ListenAddresses: [IPAddress.Loopback],
            HeartbeatInterval: TimeSpan.FromMinutes(1)));
        await server.StartAsync();

        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/voice-bridge/v1"), CancellationToken.None);
        var session = Id(910);
        await Send(client, Envelope(session, 1, "auth", new { method = "paired-token", token = "test-only-paired-token-000000000001" }));
        using var authAck = await Receive(client);
        await Send(client, Envelope(session, 2, "text.final", new { utteranceId = Id(911), text = "must not be echoed", language = "en-US" }));
        using var error = await Receive(client);

        var payload = error.RootElement.GetProperty("payload");
        Assert.Equal("error", error.RootElement.GetProperty("type").GetString());
        Assert.Equal("UNSAFE_ACTION", payload.GetProperty("code").GetString());
        Assert.Contains("built-in project test box", payload.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("must not be echoed", error.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string Envelope(string session, long sequence, string type, object payload) => JsonSerializer.Serialize(new
    {
        protocolVersion = 1,
        messageId = Id((int)sequence),
        sessionId = session,
        sequence,
        sentAt = "2026-08-13T02:00:00.000Z",
        type,
        payload
    });

    private static async Task Send(ClientWebSocket client, string value) =>
        await client.SendAsync(Encoding.UTF8.GetBytes(value), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonDocument> Receive(ClientWebSocket client)
    {
        var buffer = new byte[65_536];
        var result = await client.ReceiveAsync(buffer, CancellationToken.None);
        return JsonDocument.Parse(buffer.AsMemory(0, result.Count));
    }

    private static string Id(int value) => $"00000000-0000-4000-8000-{value:000000000000}";

    private sealed class AcceptingFocusedInput : IFocusedInputService
    {
        public LastVoiceInsertion? LastInsertion => null;
        public FocusedInputResult InsertFinal(Guid messageId, string text, DateTimeOffset sentAtUtc) => FocusedInputResult.Applied("text_inserted", "TestEditor");
        public FocusedInputResult Enter(Guid messageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Applied("enter_executed", "TestEditor");
        public FocusedInputResult DeleteLast(Guid messageId, Guid targetMessageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Applied("delete_executed", "TestEditor");
    }

    private sealed class RejectingInput : IFocusedInputService
    {
        public LastVoiceInsertion? LastInsertion => null;
        public FocusedInputResult InsertFinal(Guid messageId, string text, DateTimeOffset sentAtUtc) =>
            FocusedInputResult.Rejected("UNSAFE_ACTION", "WindowsTerminal", InputErrorReasons.SafeTestTargetNotFocused);
        public FocusedInputResult Enter(Guid messageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Rejected("UNSAFE_ACTION");
        public FocusedInputResult DeleteLast(Guid messageId, Guid targetMessageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Rejected("UNSAFE_ACTION");
    }
}
