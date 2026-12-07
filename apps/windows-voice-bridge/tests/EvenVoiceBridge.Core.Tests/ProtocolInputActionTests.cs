using System.Text.Json;
using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Core.Tests;

public sealed class ProtocolInputActionTests
{
    private const string Token = "test-only-paired-token-000000000001";

    [Fact]
    public void Recording_stop_and_final_insert_never_execute_enter()
    {
        var input = new RecordingFocusedInput();
        var processor = Processor(input);
        var connection = Authenticate(processor);
        var utteranceId = Id(50);

        var stopped = processor.Process(Message("recording.stopped", 2, new { utteranceId, stoppedAt = Utc(), reason = "released" }), connection);
        var final = processor.Process(Message("text.final", 3, new { utteranceId, text = "只插入，不发送", language = "zh-CN" }, Id(51)), connection);

        Assert.Equal("status_updated", stopped.Responses.Single().Effect);
        Assert.Equal("text_inserted", final.Responses.Single().Effect);
        Assert.Equal(1, input.InsertCount);
        Assert.Equal(0, input.EnterCount);
        Assert.Equal(0, input.DeleteCount);
    }

    [Fact]
    public void Duplicate_final_message_id_and_utterance_do_not_insert_twice()
    {
        var input = new RecordingFocusedInput();
        var processor = Processor(input);
        var connection = Authenticate(processor);
        var utteranceId = Id(60);
        var first = Message("text.final", 2, new { utteranceId, text = "once", language = "en-US" }, Id(61));

        Assert.Equal("applied", processor.Process(first, connection).Responses.Single().Status);
        Assert.Equal("ignored_duplicate", processor.Process(first, connection).Responses.Single().Status);
        Assert.Equal("ignored_duplicate", processor.Process(Message("text.final", 3, new { utteranceId, text = "once", language = "en-US" }, Id(62)), connection).Responses.Single().Status);
        Assert.Equal(1, input.InsertCount);
    }

    [Fact]
    public void Duplicate_enter_message_id_and_gesture_id_execute_once()
    {
        var input = new RecordingFocusedInput();
        var processor = Processor(input);
        var connection = Authenticate(processor);
        var gestureId = Id(70);
        var first = Message("command.enter", 2, new { gesture = "confirmed_double_press", gestureId }, Id(71));

        Assert.Equal("enter_executed", processor.Process(first, connection).Responses.Single().Effect);
        Assert.Equal("ignored_duplicate", processor.Process(first, connection).Responses.Single().Status);
        Assert.Equal("ignored_duplicate", processor.Process(Message("command.enter", 3, new { gesture = "confirmed_double_press", gestureId }, Id(72)), connection).Responses.Single().Status);
        Assert.Equal(1, input.EnterCount);
    }

    [Fact]
    public void Rejected_final_is_remembered_and_never_retried_on_replay()
    {
        var input = new RecordingFocusedInput { InsertResult = FocusedInputResult.Rejected("UNSAFE_ACTION") };
        var processor = Processor(input);
        var connection = Authenticate(processor);
        var message = Message("text.final", 2, new { utteranceId = Id(80), text = "blocked", language = "en-US" }, Id(81));

        Assert.Equal("UNSAFE_ACTION", processor.Process(message, connection).ErrorCode);
        Assert.Equal("ignored_duplicate", processor.Process(message, connection).Responses.Single().Status);
        Assert.Equal(1, input.InsertCount);
    }

    [Fact]
    public void Unauthenticated_expired_and_out_of_order_messages_never_reach_action_layer()
    {
        var input = new RecordingFocusedInput();
        var processor = Processor(input);
        var unauthenticated = processor.Process(Message("text.final", 1, new { utteranceId = Id(90), text = "no", language = "en-US" }), new ProtocolConnectionContext());
        Assert.Equal("UNAUTHORIZED", unauthenticated.ErrorCode);

        var connection = Authenticate(processor);
        var outOfOrder = processor.Process(Message("command.enter", 3, new { gesture = "confirmed_double_press", gestureId = Id(91) }), connection);
        Assert.Equal("OUT_OF_ORDER", outOfOrder.ErrorCode);
        Assert.Equal(0, input.InsertCount);
        Assert.Equal(0, input.EnterCount);
    }

    private static ProtocolV1Processor Processor(IFocusedInputService input) => new(
        Token, new PairingCodeService(), new BridgeStateStore(), new MemoryBridgeLogger(), focusedInput: input);

    private static ProtocolConnectionContext Authenticate(ProtocolV1Processor processor)
    {
        var connection = new ProtocolConnectionContext();
        Assert.Null(processor.Process(Message("auth", 1, new { method = "paired-token", token = Token }), connection).ErrorCode);
        return connection;
    }

    private static string Message(string type, long sequence, object payload, string? messageId = null) => JsonSerializer.Serialize(new
    {
        protocolVersion = 1,
        messageId = messageId ?? Id((int)sequence),
        sessionId = Id(900),
        sequence,
        sentAt = Utc(),
        type,
        payload
    });

    private static string Utc() => DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
    private static string Id(int value) => $"00000000-0000-4000-8000-{value:000000000000}";

    private sealed class RecordingFocusedInput : IFocusedInputService
    {
        public int InsertCount { get; private set; }
        public int EnterCount { get; private set; }
        public int DeleteCount { get; private set; }
        public FocusedInputResult InsertResult { get; set; } = FocusedInputResult.Applied("text_inserted", "TestEditor");
        public LastVoiceInsertion? LastInsertion => null;
        public FocusedInputResult InsertFinal(Guid messageId, string text, DateTimeOffset sentAtUtc) { InsertCount++; return InsertResult; }
        public FocusedInputResult Enter(Guid messageId, DateTimeOffset sentAtUtc) { EnterCount++; return FocusedInputResult.Applied("enter_executed", "TestEditor"); }
        public FocusedInputResult DeleteLast(Guid messageId, Guid targetMessageId, DateTimeOffset sentAtUtc) { DeleteCount++; return FocusedInputResult.Applied("delete_executed", "TestEditor"); }
    }
}
