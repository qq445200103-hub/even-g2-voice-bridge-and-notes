using System.Net.WebSockets;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EvenVoiceBridge.Core;

BridgeWebSocketServer? selfTestServer = null;
string? selfTestToken = null;
var selfTestLogger = new SimulatorLogger();
if (args is ["--self-test"])
{
    var port = FreePort();
    var state = new BridgeStateStore();
    var pairingCodes = new PairingCodeService();
    var pairingCode = pairingCodes.Generate();
    var processor = new ProtocolV1Processor("test-only-self-test-token-000000001", pairingCodes, state, selfTestLogger, focusedInput: new SimulatorInput());
    selfTestServer = new BridgeWebSocketServer(processor, state, selfTestLogger, new BridgeServerOptions(Port: port, ListenAddresses: [IPAddress.Loopback]));
    await selfTestServer.StartAsync();
    args = ["--uri", $"ws://127.0.0.1:{port}/voice-bridge/v1", "--pairing-code"];
    selfTestToken = pairingCode.Value;
}

if (!TryOptions(args, out var options, out var error))
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine("Usage: dotnet run --project tools/EvenVoiceBridge.Simulator -- --uri ws://localhost:43127/voice-bridge/v1 --pairing-code [--focus-delay 5] [--exercise-actions]");
    return 2;
}

var token = selfTestToken ?? Environment.GetEnvironmentVariable("EVB_SIMULATOR_TOKEN");
if (string.IsNullOrEmpty(token)) token = ReadSecret("Token / short-term pairing code: ");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("A token is required.");
    return 2;
}

using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using var socket = new ClientWebSocket();
await socket.ConnectAsync(options.Uri, cancellation.Token);
var sessionId = Guid.NewGuid();
long sequence = 0;

await SendAndExpect("auth", new { method = options.Method, token }, "ack");
if (options.Method == "pairing-token")
{
    await SendAndExpect("pair.request", new { clientInstanceId = Guid.NewGuid(), clientName = "Local simulator" }, "ack");
    using var pairAccept = await ReceiveJson(socket, cancellation.Token);
    if (pairAccept.RootElement.GetProperty("type").GetString() != "pair.accept")
        throw new InvalidOperationException("pair.request: expected pair.accept after ACK.");
    Console.WriteLine("OK pair.request -> pair.accept");
}
var utteranceId = Guid.NewGuid();
await SendAndExpect("recording.started", new { utteranceId, startedAt = UtcNow() }, "ack");
await SendAndExpect("recording.stopped", new { utteranceId, stoppedAt = UtcNow(), reason = "user_stopped" }, "ack");
await SendAndExpect("stt.partial", new { utteranceId, text = "preview only", language = "en-US", revision = 1 }, "ack");
if (options.FocusDelaySeconds > 0)
{
    Console.WriteLine("recording.stopped and stt.partial were ACKed; no input action was requested.");
    for (var remaining = options.FocusDelaySeconds; remaining > 0; remaining--)
    {
        Console.WriteLine($"Click the built-in project test box now. Sending text.final in {remaining}s...");
        await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token);
    }
}
var finalMessageId = await SendAndExpect("text.final", new { utteranceId, text = "simulated final text", language = "en-US" }, "ack");
if (options.ExerciseActions)
{
    await SendAndExpect("command.delete_last", new
    {
        gesture = "double_press",
        gestureId = Guid.NewGuid(),
        targetMessageId = finalMessageId,
        strategy = "exact_last_insertion"
    }, "ack");
    await SendAndExpect("text.final", new { utteranceId = Guid.NewGuid(), text = "double click target", language = "en-US" }, "ack");
    await SendAndExpect("command.enter", new { gesture = "confirmed_double_press", gestureId = Guid.NewGuid() }, "ack");
}
await SendAndExpect("ping", new { pingId = Guid.NewGuid() }, "pong");

Console.WriteLine("Simulator completed: auth, recording states, partial, final and ping all received expected responses.");
if (selfTestServer is not null)
{
    await selfTestServer.DisposeAsync();
}
return 0;

async Task<Guid> SendAndExpect(string type, object payload, string expectedType)
{
    var messageId = Guid.NewGuid();
    var json = JsonSerializer.Serialize(new
    {
        protocolVersion = 1,
        messageId,
        sessionId,
        sequence = ++sequence,
        sentAt = UtcNow(),
        type,
        payload
    });
    await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, cancellation.Token);
    using var response = await ReceiveJson(socket, cancellation.Token);
    var actualType = response.RootElement.GetProperty("type").GetString();
    if (!string.Equals(actualType, expectedType, StringComparison.Ordinal))
    {
        var detail = actualType == "error" && response.RootElement.TryGetProperty("payload", out var errorPayload)
            ? $" code={errorPayload.GetProperty("code").GetString()}; reason={errorPayload.GetProperty("message").GetString()}"
            : string.Empty;
        throw new InvalidOperationException($"{type}: expected {expectedType}, received {actualType}.{detail}");
    }

    if (actualType == "ack")
    {
        var acknowledged = response.RootElement.GetProperty("payload").GetProperty("acknowledgedMessageId").GetGuid();
        if (acknowledged != messageId) throw new InvalidOperationException($"{type}: ACK correlation did not match.");
    }
    Console.WriteLine($"OK {type} -> {actualType}");
    return messageId;
}

static async Task<JsonDocument> ReceiveJson(ClientWebSocket socket, CancellationToken cancellationToken)
{
    var buffer = new byte[65_536];
    using var stream = new MemoryStream();
    while (true)
    {
        var result = await socket.ReceiveAsync(buffer, cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("Server closed the connection.");
        stream.Write(buffer, 0, result.Count);
        if (result.EndOfMessage) return JsonDocument.Parse(stream.ToArray());
    }
}

static string UtcNow() => DateTimeOffset.UtcNow.UtcDateTime.ToString("O");

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static bool TryOptions(string[] arguments, out SimulatorOptions value, out string error)
{
    Uri? uri = null;
    var method = "paired-token";
    var exerciseActions = false;
    var focusDelaySeconds = 0;
    for (var index = 0; index < arguments.Length; index++)
    {
        if (arguments[index] == "--uri" && index + 1 < arguments.Length && Uri.TryCreate(arguments[++index], UriKind.Absolute, out var parsed)) uri = parsed;
        else if (arguments[index] == "--pairing-code") method = "pairing-token";
        else if (arguments[index] == "--exercise-actions") exerciseActions = true;
        else if (arguments[index] == "--focus-delay" && index + 1 < arguments.Length && int.TryParse(arguments[++index], out var delay) && delay is >= 0 and <= 30) focusDelaySeconds = delay;
        else
        {
            value = default!;
            error = $"Unknown or incomplete argument: {arguments[index]}";
            return false;
        }
    }

    if (uri is null || uri.Scheme != "ws")
    {
        value = default!;
        error = "A ws:// URI and token are required.";
        return false;
    }

    value = new SimulatorOptions(uri, method, exerciseActions, focusDelaySeconds);
    error = string.Empty;
    return true;
}

static string ReadSecret(string prompt)
{
    Console.Write(prompt);
    if (Console.IsInputRedirected) return Console.ReadLine() ?? string.Empty;
    var builder = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace && builder.Length > 0) builder.Length--;
        else if (!char.IsControl(key.KeyChar)) builder.Append(key.KeyChar);
    }
    Console.WriteLine();
    return builder.ToString();
}

internal sealed record SimulatorOptions(Uri Uri, string Method, bool ExerciseActions, int FocusDelaySeconds);

internal sealed class SimulatorLogger : IBridgeLogger
{
    public void Protocol(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? endpoint = null) { }
    public void Security(string eventName, string errorCode, Guid? messageId = null, string? endpoint = null) { }
    public void Action(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? targetApplication = null, string? errorCode = null) { }
    public void Dispose() { }
}

internal sealed class SimulatorInput : IFocusedInputService
{
    public LastVoiceInsertion? LastInsertion => null;
    public FocusedInputResult InsertFinal(Guid messageId, string text, DateTimeOffset sentAtUtc) => FocusedInputResult.Applied("text_inserted", "Simulator");
    public FocusedInputResult Enter(Guid messageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Rejected("UNSAFE_ACTION");
    public FocusedInputResult DeleteLast(Guid messageId, Guid targetMessageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Rejected("UNSAFE_ACTION");
}
