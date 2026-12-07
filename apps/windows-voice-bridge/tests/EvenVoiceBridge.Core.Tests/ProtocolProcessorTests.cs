using System.Text.Json;
using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Core.Tests;

public sealed class ProtocolProcessorTests
{
    private const string Token = "test-only-paired-token-000000000001";
    private readonly BridgeStateStore _state = new();
    private readonly MemoryBridgeLogger _log = new();

    [Fact]
    public void Unauthenticated_message_cannot_change_state()
    {
        var processor = CreateProcessor();
        var connection = new ProtocolConnectionContext();

        var result = processor.Process(Message("recording.started", 1, new
        {
            utteranceId = Id(90),
            startedAt = "2026-08-13T02:00:00.000Z"
        }), connection);

        Assert.Equal("UNAUTHORIZED", result.ErrorCode);
        Assert.Equal(BridgeStatus.NotStarted, _state.Current.Status);
    }

    [Fact]
    public void Recording_stop_only_sets_recognizing_and_final_only_records_length()
    {
        var processor = CreateProcessor();
        var connection = Authenticated(processor);
        var utterance = Id(100);

        processor.Process(Message("recording.started", 2, new
        {
            utteranceId = utterance,
            startedAt = "2026-08-13T02:00:01.000Z"
        }), connection);
        var stopped = processor.Process(Message("recording.stopped", 3, new
        {
            utteranceId = utterance,
            stoppedAt = "2026-08-13T02:00:03.000Z",
            reason = "released"
        }), connection);

        Assert.Equal(BridgeStatus.Recognizing, _state.Current.Status);
        Assert.Equal("status_updated", stopped.Responses.Single().Effect);
        Assert.DoesNotContain(stopped.Responses, response => response.Effect is "enter_executed" or "text_inserted");

        var final = processor.Process(Message("text.final", 4, new
        {
            utteranceId = utterance,
            text = "绝不能进入日志或输入框",
            language = "zh-CN"
        }), connection);

        Assert.Equal(BridgeStatus.FinalTextReceived, _state.Current.Status);
        Assert.Equal(11, _state.Current.FinalTextLength);
        Assert.Equal("UNSAFE_ACTION", final.ErrorCode);
        Assert.DoesNotContain("绝不能进入日志或输入框", _log.Joined, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("command.enter")]
    [InlineData("command.delete_last")]
    public void Commands_are_rejected_when_no_input_action_service_is_configured(string type)
    {
        var processor = CreateProcessor();
        var connection = Authenticated(processor);
        object payload = type == "command.enter"
            ? new { gesture = "confirmed_double_press", gestureId = Id(200) }
            : new { gesture = "double_press", gestureId = Id(201), targetMessageId = Id(199), strategy = "exact_last_insertion" };

        var result = processor.Process(Message(type, 2, payload), connection);

        Assert.Equal("UNSAFE_ACTION", result.ErrorCode);
        Assert.DoesNotContain(result.Responses, response => response.Effect is "enter_executed" or "delete_executed");
    }

    [Fact]
    public void Commands_with_executable_fields_are_invalid_before_routing()
    {
        var processor = CreateProcessor();
        var connection = Authenticated(processor);
        var result = processor.Process(Message("command.enter", 2, new
        {
            gesture = "confirmed_double_press",
            gestureId = Id(210),
            script = "not-allowed"
        }), connection);

        Assert.Equal("INVALID_MESSAGE", result.ErrorCode);
    }

    [Fact]
    public void Pair_request_requires_short_lived_pairing_authentication()
    {
        var processor = CreateProcessor();
        var connection = Authenticated(processor);
        var result = processor.Process(Message("pair.request", 2, new
        {
            clientInstanceId = Id(215),
            clientName = "Test phone"
        }), connection);

        Assert.Equal("UNAUTHORIZED", result.ErrorCode);
    }

    [Fact]
    public void Short_lived_pairing_auth_can_request_a_long_term_token_without_logging_it()
    {
        var codes = new PairingCodeService();
        var code = codes.Generate();
        var processor = new ProtocolV1Processor(Token, codes, _state, _log);
        var connection = new ProtocolConnectionContext();
        Assert.Null(processor.Process(Message("auth", 1, new { method = "pairing-token", token = code.Value }), connection).ErrorCode);

        var result = processor.Process(Message("pair.request", 2, new { clientInstanceId = Id(216), clientName = "Test phone" }), connection);

        Assert.Equal(["ack", "pair.accept"], result.Responses.Select(response => response.Type));
        Assert.Equal(Token, result.Responses.Single(response => response.Type == "pair.accept").PairingToken);
        Assert.DoesNotContain(Token, _log.Joined, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_and_out_of_order_messages_have_stable_results()
    {
        var processor = CreateProcessor();
        var connection = Authenticated(processor);
        var started = Message("recording.started", 2, new
        {
            utteranceId = Id(300),
            startedAt = "2026-08-13T02:00:01.000Z"
        }, Id(301));

        Assert.Null(processor.Process(started, connection).ErrorCode);
        Assert.Equal("ignored_duplicate", processor.Process(started, connection).Responses.Single().Status);
        Assert.Equal("OUT_OF_ORDER", processor.Process(Message("ping", 4, new { pingId = Id(302) }), connection).ErrorCode);
    }

    [Fact]
    public void Exact_long_term_auth_replay_reauthenticates_a_reconnected_socket()
    {
        var processor = CreateProcessor();
        var auth = Message("auth", 1, new { method = "paired-token", token = Token }, Id(310));
        var firstConnection = new ProtocolConnectionContext();
        Assert.Equal("applied", processor.Process(auth, firstConnection).Responses.Single().Status);
        _state.ClientDisconnected();

        var reconnected = new ProtocolConnectionContext();
        var replay = processor.Process(auth, reconnected);

        Assert.True(reconnected.Authenticated);
        Assert.Equal("ignored_duplicate", replay.Responses.Single().Status);
        Assert.Equal(BridgeStatus.Connected, _state.Current.Status);
        Assert.True(_state.Current.PhoneConnected);
    }

    [Fact]
    public void Final_text_is_deduplicated_by_utterance_even_with_a_new_message_id()
    {
        var processor = CreateProcessor();
        var connection = Authenticated(processor);
        var utteranceId = Id(320);
        var first = processor.Process(Message("text.final", 2, new { utteranceId, text = "first", language = "en-US" }, Id(321)), connection);
        var replay = processor.Process(Message("text.final", 3, new { utteranceId, text = "first", language = "en-US" }, Id(322)), connection);

        Assert.Equal("UNSAFE_ACTION", first.ErrorCode);
        Assert.Equal("ignored_duplicate", replay.Responses.Single().Status);
        Assert.Equal(5, _state.Current.FinalTextLength);
    }

    [Fact]
    public void Version_mismatch_and_oversized_input_are_rejected()
    {
        var processor = CreateProcessor();
        var connection = new ProtocolConnectionContext();
        var wrongVersion = Message("auth", 1, new { method = "paired-token", token = Token }).Replace("\"protocolVersion\":1", "\"protocolVersion\":2", StringComparison.Ordinal);

        Assert.Equal("VERSION_MISMATCH", processor.Process(wrongVersion, connection).ErrorCode);
        var sizeLimited = CreateProcessor(maxMessageBytes: 128);
        Assert.Equal("INVALID_MESSAGE", sizeLimited.Process(new string('x', 129), new ProtocolConnectionContext()).ErrorCode);
    }

    private ProtocolV1Processor CreateProcessor(int maxMessageBytes = 65_536) =>
        new(Token, new PairingCodeService(), _state, _log, new ProtocolLimits(MaxMessageBytes: maxMessageBytes));

    private ProtocolConnectionContext Authenticated(ProtocolV1Processor processor)
    {
        var connection = new ProtocolConnectionContext();
        var result = processor.Process(Message("auth", 1, new { method = "paired-token", token = Token }), connection);
        Assert.True(connection.Authenticated);
        Assert.Null(result.ErrorCode);
        return connection;
    }

    private static string Message(string type, long sequence, object payload, string? messageId = null) => JsonSerializer.Serialize(new
    {
        protocolVersion = 1,
        messageId = messageId ?? Id((int)sequence),
        sessionId = Id(900),
        sequence,
        sentAt = "2026-08-13T02:00:00.000Z",
        type,
        payload
    });

    private static string Id(int value) => $"00000000-0000-4000-8000-{value:000000000000}";
}
