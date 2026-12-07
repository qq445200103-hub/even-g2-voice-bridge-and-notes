using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EvenVoiceBridge.Protocol.V1;

/// <summary>
/// Transport model for dispatch. Validate the incoming JSON against
/// schema/v1/envelope.schema.json before deserializing or acting on Payload.
/// </summary>
public sealed record EnvelopeV1(
    [property: JsonPropertyName("protocolVersion")] int ProtocolVersion,
    [property: JsonPropertyName("messageId")] Guid MessageId,
    [property: JsonPropertyName("sessionId")] Guid SessionId,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("sentAt")] DateTimeOffset SentAt,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("payload")] JsonElement Payload)
{
    public TPayload DeserializePayload<TPayload>(JsonSerializerOptions? options = null) =>
        Payload.Deserialize<TPayload>(options ?? ProtocolV1Json.Options)
        ?? throw new JsonException($"Payload for {Type} could not be deserialized.");
}

public sealed record HelloPayload(
    string Role,
    string AppVersion,
    IReadOnlyList<int> SupportedProtocolVersions);

public sealed record AuthPayload(string Method, string Token);

public sealed record PairRequestPayload(Guid ClientInstanceId, string ClientName);

public sealed record PairAcceptPayload(Guid PairingId, string PairingToken, DateTimeOffset AcceptedAt);

public sealed record RecordingStartedPayload(Guid UtteranceId, DateTimeOffset StartedAt);

public sealed record RecordingStoppedPayload(Guid UtteranceId, DateTimeOffset StoppedAt, string Reason);

public sealed record SttPartialPayload(Guid UtteranceId, string Text, string Language, long Revision);

public sealed record TextFinalPayload(Guid UtteranceId, string Text, string Language);

public sealed record CommandEnterPayload(string Gesture, Guid GestureId);

public sealed record CommandDeleteLastPayload(
    string Gesture,
    Guid GestureId,
    Guid TargetMessageId,
    string Strategy);

public sealed record AckPayload(Guid AcknowledgedMessageId, string Status, string Effect);

public sealed record ErrorPayload(
    string Code,
    string Message,
    bool Retryable,
    Guid? RelatedMessageId = null);

public sealed record PingPayload(Guid PingId);

public sealed record PongPayload(Guid PingId, Guid PingMessageId);

public static class ProtocolV1Constants
{
    public const int Version = 1;
    public const int AckTimeoutMilliseconds = 2_000;
    public const int HeartbeatIntervalMilliseconds = 10_000;
    public const int PongTimeoutMilliseconds = 5_000;
    public const int MaxMissedHeartbeats = 3;
    public const int DedupCacheTtlMilliseconds = 86_400_000;
    public const int DedupCacheMaxEntries = 10_000;
}

public static class ProtocolV1Json
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
}
