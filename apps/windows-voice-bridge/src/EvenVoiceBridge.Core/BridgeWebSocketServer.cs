using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EvenVoiceBridge.Core;

public sealed record BridgeServerOptions(
    int Port = 43127,
    IReadOnlyList<IPAddress>? ListenAddresses = null,
    int MaxConnections = 2,
    int MaxMessageBytes = 65_536,
    TimeSpan? HeartbeatInterval = null,
    TimeSpan? PongTimeout = null,
    int MaxMissedHeartbeats = 3,
    TimeSpan? AuthenticationTimeout = null)
{
    public IReadOnlyList<IPAddress> Addresses => ListenAddresses ?? [IPAddress.Loopback];
    public TimeSpan Heartbeat => HeartbeatInterval ?? TimeSpan.FromSeconds(10);
    public TimeSpan PongWait => PongTimeout ?? TimeSpan.FromSeconds(5);
    public TimeSpan AuthTimeout => AuthenticationTimeout ?? TimeSpan.FromSeconds(5);
}

public sealed class BridgeWebSocketServer : IAsyncDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly ProtocolV1Processor _processor;
    private readonly BridgeStateStore _state;
    private readonly IBridgeLogger _logger;
    private readonly BridgeServerOptions _options;
    private readonly SemaphoreSlim _connectionSlots;
    private WebApplication? _application;

    public BridgeWebSocketServer(
        ProtocolV1Processor processor,
        BridgeStateStore state,
        IBridgeLogger logger,
        BridgeServerOptions options)
    {
        if (!BridgeSettings.IsValidPort(options.Port)) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxConnections < 1 || options.MaxMessageBytes < 1024 || options.Heartbeat <= TimeSpan.Zero ||
            options.PongWait <= TimeSpan.Zero || options.MaxMissedHeartbeats < 1 || options.AuthTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Server limits and timeouts must be positive.");
        if (options.Addresses.Count == 0 || options.Addresses.Any(address => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)))
            throw new ArgumentException("Explicit loopback or private IPv4 addresses are required.", nameof(options));
        _processor = processor;
        _state = state;
        _logger = logger;
        _options = options;
        _connectionSlots = new SemaphoreSlim(options.MaxConnections, options.MaxConnections);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_application is not null) return;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = _options.MaxMessageBytes;
            foreach (var address in _options.Addresses.Distinct())
            {
                server.Listen(address, _options.Port, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            }
        });

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = _options.Heartbeat
        });
        app.MapGet("/health", () => Results.Json(new { service = "Even Voice Bridge", protocolVersion = 1 }));
        app.Map("/voice-bridge/v1", HandleRequestAsync);
        await app.StartAsync(cancellationToken);
        _application = app;
        _state.ServiceStarted(_options.Port, _options.Addresses);
        _logger.Protocol("service_started");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var app = _application;
        if (app is null) return;
        _application = null;
        await app.StopAsync(cancellationToken);
        await app.DisposeAsync();
        _state.ServiceStopped();
        _logger.Protocol("service_stopped");
    }

    private async Task HandleRequestAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!await _connectionSlots.WaitAsync(0, context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        var endpoint = context.Connection.RemoteIpAddress?.ToString();
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var connection = new ProtocolConnectionContext();
            _logger.Protocol("socket_connected", endpoint: endpoint);
            await RunConnectionAsync(socket, connection, endpoint, context.RequestAborted);
        }
        finally
        {
            _connectionSlots.Release();
            _state.ClientDisconnected();
            _logger.Protocol("socket_disconnected", endpoint: endpoint);
        }
    }

    private async Task RunConnectionAsync(
        WebSocket socket,
        ProtocolConnectionContext connection,
        string? endpoint,
        CancellationToken cancellationToken)
    {
        using var connectionLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var sendGate = new SemaphoreSlim(1, 1);
        var heartbeatTask = RunHeartbeatAsync(socket, connection, sendGate, connectionLifetime.Token);
        try
        {
            while (socket.State == WebSocketState.Open && !connectionLifetime.Token.IsCancellationRequested)
            {
                ReceiveOutcome received;
                if (connection.Authenticated)
                {
                    received = await ReceiveTextAsync(socket, connectionLifetime.Token);
                }
                else
                {
                    var pendingReceive = ReceiveTextAsync(socket, connectionLifetime.Token);
                    var completed = await Task.WhenAny(
                        pendingReceive,
                        Task.Delay(_options.AuthTimeout, connectionLifetime.Token));
                    if (completed != pendingReceive)
                    {
                        await SendResponsesAsync(socket, ErrorOnly("UNAUTHORIZED"), Guid.NewGuid(), connection, sendGate, connectionLifetime.Token);
                        await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Authentication timed out.", connectionLifetime.Token);
                        try { await pendingReceive.WaitAsync(TimeSpan.FromSeconds(1), connectionLifetime.Token); }
                        catch (Exception exception) when (exception is TimeoutException or WebSocketException or OperationCanceledException) { }
                        break;
                    }
                    received = await pendingReceive;
                }
                if (received.CloseRequested) break;
                if (received.TooLarge)
                {
                    await SendResponsesAsync(socket, ErrorOnly("INVALID_MESSAGE"), Guid.NewGuid(), connection, sendGate, connectionLifetime.Token);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Message exceeds the configured limit.", connectionLifetime.Token);
                    break;
                }
                if (received.InvalidType)
                {
                    await SendResponsesAsync(socket, ErrorOnly("INVALID_MESSAGE"), Guid.NewGuid(), connection, sendGate, connectionLifetime.Token);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidMessageType, "Only UTF-8 JSON text is accepted.", connectionLifetime.Token);
                    break;
                }

                var result = _processor.Process(received.Text!, connection, endpoint);
                await SendResponsesAsync(socket, result.Responses, TryMessageId(received.Text!), connection, sendGate, connectionLifetime.Token);
                if (result.ErrorCode == "UNAUTHORIZED")
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Authentication required.", connectionLifetime.Token);
                    break;
                }
            }
        }
        finally
        {
            connectionLifetime.Cancel();
            try { await heartbeatTask; } catch (Exception exception) when (exception is OperationCanceledException or WebSocketException) { }
        }
    }

    private async Task RunHeartbeatAsync(
        WebSocket socket,
        ProtocolConnectionContext connection,
        SemaphoreSlim sendGate,
        CancellationToken cancellationToken)
    {
        var tick = _options.Heartbeat < _options.PongWait ? _options.Heartbeat : _options.PongWait;
        using var timer = new PeriodicTimer(tick);
        var lastPingAttemptUtc = DateTimeOffset.UtcNow;
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (!connection.Authenticated || socket.State != WebSocketState.Open) continue;
            var now = DateTimeOffset.UtcNow;
            if (connection.PendingPingSentAtUtc is not null && now - connection.PendingPingSentAtUtc >= _options.PongWait)
            {
                connection.MissedHeartbeats++;
                connection.PendingPingId = null;
                connection.PendingPingMessageId = null;
                connection.PendingPingSentAtUtc = null;
                if (connection.MissedHeartbeats >= _options.MaxMissedHeartbeats)
                {
                    _logger.Security("heartbeat_timeout", "INTERNAL_ERROR");
                    await CloseIfOpenAsync(socket, WebSocketCloseStatus.EndpointUnavailable, "Heartbeat timed out.", cancellationToken);
                    return;
                }
            }

            if (connection.PendingPingId is not null) continue;
            if (now - lastPingAttemptUtc < _options.Heartbeat) continue;
            var pingId = Guid.NewGuid();
            var pingMessageId = Guid.NewGuid();
            connection.PendingPingId = pingId;
            connection.PendingPingMessageId = pingMessageId;
            connection.PendingPingSentAtUtc = now;
            lastPingAttemptUtc = now;
            var ping = new ProtocolResponse("ping", pingMessageId, PingId: pingId, EnvelopeMessageId: pingMessageId);
            await SendResponsesAsync(socket, [ping], pingMessageId, connection, sendGate, cancellationToken);
        }
    }

    private async Task<ReceiveOutcome> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var rented = ArrayPool<byte>.Shared.Rent(Math.Min(_options.MaxMessageBytes, 8192));
        try
        {
            using var stream = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(rented, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close) return new ReceiveOutcome(CloseRequested: true);
                if (result.MessageType != WebSocketMessageType.Text) return new ReceiveOutcome(InvalidType: true);
                if (stream.Length + result.Count > _options.MaxMessageBytes) return new ReceiveOutcome(TooLarge: true);
                stream.Write(rented, 0, result.Count);
                if (result.EndOfMessage) break;
            }

            try
            {
                return new ReceiveOutcome(Text: StrictUtf8.GetString(stream.GetBuffer(), 0, (int)stream.Length));
            }
            catch (DecoderFallbackException)
            {
                return new ReceiveOutcome(InvalidType: true);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async Task SendResponsesAsync(
        WebSocket socket,
        IReadOnlyList<ProtocolResponse> responses,
        Guid relatedMessageId,
        ProtocolConnectionContext connection,
        SemaphoreSlim sendGate,
        CancellationToken cancellationToken)
    {
        await sendGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var response in responses)
            {
                var bytes = Encoding.UTF8.GetBytes(SerializeResponse(response, relatedMessageId, connection));
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
            }
        }
        finally { sendGate.Release(); }
    }

    private static string SerializeResponse(ProtocolResponse response, Guid relatedMessageId, ProtocolConnectionContext connection)
    {
        object payload = response.Type switch
        {
            "ack" => new { acknowledgedMessageId = response.MessageId, status = response.Status, effect = response.Effect },
            "error" => new { code = response.ErrorCode, message = SafeErrorMessage(response.ErrorCode, response.ErrorReason), retryable = response.Retryable, relatedMessageId },
            "pong" => new { pingId = response.PingId, pingMessageId = response.MessageId },
            "ping" => new { pingId = response.PingId },
            "pair.accept" => new { pairingId = response.PairingId, pairingToken = response.PairingToken, acceptedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O") },
            _ => throw new InvalidOperationException("Unsupported response type.")
        };
        return JsonSerializer.Serialize(new
        {
            protocolVersion = 1,
            messageId = response.EnvelopeMessageId ?? Guid.NewGuid(),
            sessionId = connection.ServerSessionId,
            sequence = connection.NextServerSequence++,
            sentAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
            type = response.Type,
            payload
        });
    }

    private static IReadOnlyList<ProtocolResponse> ErrorOnly(string code) =>
        [new ProtocolResponse("error", Guid.NewGuid(), ErrorCode: code)];

    private static Guid TryMessageId(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("messageId", out var id) && Guid.TryParse(id.GetString(), out var parsed)
                ? parsed
                : Guid.NewGuid();
        }
        catch (JsonException)
        {
            return Guid.NewGuid();
        }
    }

    private static string SafeErrorMessage(string? code, string? reason) => reason switch
    {
        InputErrorReasons.SafeTestTargetNotFocused => "Safe test mode requires the built-in project test box to have focus.",
        InputErrorReasons.SendInputRejected => "Windows rejected the fixed input action. Check integrity level and the selected injection strategy.",
        InputErrorReasons.InputPaused => "Input actions are paused.",
        InputErrorReasons.BlockedApplication => "The foreground application is blocked by the input safety policy.",
        InputErrorReasons.NoForegroundTarget => "No foreground input target is available.",
        InputErrorReasons.FocusChangedDuringAction => "The foreground target changed while the action was running.",
        InputErrorReasons.MessageExpired => "The input action message has expired.",
        InputErrorReasons.TextEmpty => "Final text must not be empty.",
        InputErrorReasons.TextTooLong => "Final text exceeds the configured safe length.",
        InputErrorReasons.DeleteTargetUnavailable => "There is no matching safe insertion to delete.",
        InputErrorReasons.DeleteWindowExpired => "The safe deletion window has expired.",
        InputErrorReasons.DeleteApplicationUnverified => "Safe deletion is not verified for this application.",
        _ => code switch
        {
            "UNAUTHORIZED" => "Authentication is required.",
            "VERSION_MISMATCH" => "Only protocol version 1 is supported.",
            "OUT_OF_ORDER" => "The message sequence is out of order.",
            "DUPLICATE" => "The message identifier was reused with different content.",
            "UNSAFE_ACTION" => "The input safety policy rejected this action.",
            "FOCUS_CHANGED" => "The foreground input target changed.",
            "INTERNAL_ERROR" => "The Windows input action failed.",
            _ => "The message is invalid."
        }
    };

    internal static string SafeErrorMessageForTest(string? code, string? reason) => SafeErrorMessage(code, reason);

    private static async Task CloseIfOpenAsync(WebSocket socket, WebSocketCloseStatus status, string description, CancellationToken cancellationToken)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await socket.CloseOutputAsync(status, description, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _connectionSlots.Dispose();
    }

    private sealed record ReceiveOutcome(string? Text = null, bool CloseRequested = false, bool TooLarge = false, bool InvalidType = false);
}
