using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EvenVoiceBridge.Core;

public sealed record ProtocolLimits(
    int MaxMessageBytes = 65_536,
    int DedupeCacheEntries = 10_000,
    TimeSpan? DedupeCacheTtl = null)
{
    public TimeSpan CacheTtl => DedupeCacheTtl ?? TimeSpan.FromHours(24);
}

public sealed class ProtocolConnectionContext
{
    public bool Authenticated { get; internal set; }
    public string? AuthMethod { get; internal set; }
    public Guid? SessionId { get; internal set; }
    public DateTimeOffset LastHeartbeatUtc { get; internal set; } = DateTimeOffset.UtcNow;
    internal Guid ServerSessionId { get; } = Guid.NewGuid();
    internal long NextServerSequence { get; set; } = 1;
    internal Guid? PendingPingId { get; set; }
    internal Guid? PendingPingMessageId { get; set; }
    internal DateTimeOffset? PendingPingSentAtUtc { get; set; }
    internal int MissedHeartbeats { get; set; }
}

public sealed record ProtocolResponse(
    string Type,
    Guid MessageId,
    string? Status = null,
    string? Effect = null,
    string? ErrorCode = null,
    string? ErrorReason = null,
    bool Retryable = false,
    Guid? PingId = null,
    Guid? PairingId = null,
    string? PairingToken = null,
    Guid? EnvelopeMessageId = null);

public sealed record ProtocolProcessResult(
    IReadOnlyList<ProtocolResponse> Responses,
    string? ErrorCode = null)
{
    public static ProtocolProcessResult Empty { get; } = new([]);
}

internal sealed record ParsedEnvelope(
    int ProtocolVersion,
    Guid MessageId,
    Guid SessionId,
    long Sequence,
    DateTimeOffset SentAt,
    string Type,
    JsonElement Payload,
    string Fingerprint);

internal sealed record SeenMessage(string Fingerprint, DateTimeOffset SeenAt);
internal sealed record SequenceState(long Sequence, DateTimeOffset SeenAt);

public sealed class ProtocolV1Processor
{
    private static readonly HashSet<string> MessageTypes =
    [
        "hello", "auth", "pair.request", "pair.accept", "recording.started", "recording.stopped",
        "stt.partial", "text.final", "command.enter", "command.delete_last", "ack", "error", "ping", "pong"
    ];

    private readonly object _gate = new();
    private readonly string _longTermToken;
    private readonly PairingCodeService _pairingCodes;
    private readonly BridgeStateStore _state;
    private readonly IBridgeLogger _logger;
    private readonly IFocusedInputService _focusedInput;
    private readonly ProtocolLimits _limits;
    private readonly Dictionary<Guid, SeenMessage> _seen = [];
    private readonly Dictionary<Guid, DateTimeOffset> _seenUtterances = [];
    private readonly Dictionary<Guid, DateTimeOffset> _seenGestures = [];
    private readonly Dictionary<Guid, SequenceState> _lastSequence = [];
    private readonly Queue<Guid> _seenOrder = [];
    private readonly Queue<Guid> _utteranceOrder = [];
    private readonly Queue<Guid> _gestureOrder = [];

    public ProtocolV1Processor(
        string longTermToken,
        PairingCodeService pairingCodes,
        BridgeStateStore state,
        IBridgeLogger logger,
        ProtocolLimits? limits = null,
        IFocusedInputService? focusedInput = null)
    {
        _longTermToken = longTermToken;
        _pairingCodes = pairingCodes;
        _state = state;
        _logger = logger;
        _focusedInput = focusedInput ?? RejectingFocusedInputService.Instance;
        _limits = limits ?? new ProtocolLimits();
    }

    public ProtocolProcessResult Process(string json, ProtocolConnectionContext connection, string? endpoint = null)
    {
        var stopwatch = Stopwatch.StartNew();
        if (Encoding.UTF8.GetByteCount(json) > _limits.MaxMessageBytes)
        {
            return Fail("INVALID_MESSAGE", false, null, endpoint);
        }

        var parsed = Parse(json, out var parseError);
        if (parsed is null)
        {
            return Fail(parseError ?? "INVALID_MESSAGE", false, null, endpoint);
        }

        if (!ValidatePayload(parsed.Type, parsed.Payload))
        {
            return Fail("INVALID_MESSAGE", false, parsed.MessageId, endpoint);
        }

        if (!connection.Authenticated && parsed.Type != "auth")
        {
            return Fail("UNAUTHORIZED", false, parsed.MessageId, endpoint);
        }

        if (connection.Authenticated && parsed.Type == "auth")
        {
            return Fail("INVALID_MESSAGE", false, parsed.MessageId, endpoint);
        }

        if (connection.Authenticated && connection.SessionId != parsed.SessionId)
        {
            return Fail("INVALID_MESSAGE", false, parsed.MessageId, endpoint);
        }

        lock (_gate)
        {
            Prune(DateTimeOffset.UtcNow);
            if (_seen.TryGetValue(parsed.MessageId, out var existing))
            {
                if (!PairingCodeService.FixedTimeEquals(existing.Fingerprint, parsed.Fingerprint))
                {
                    return Fail("DUPLICATE", false, parsed.MessageId, endpoint);
                }

                if (parsed.Type == "auth")
                {
                    if (!Authenticate(parsed.Payload, out var replayedMethod))
                    {
                        return Fail("UNAUTHORIZED", false, parsed.MessageId, endpoint);
                    }
                    connection.Authenticated = true;
                    connection.AuthMethod = replayedMethod;
                    connection.SessionId = parsed.SessionId;
                    _state.Update(current => current with
                    {
                        Status = BridgeStatus.Connected,
                        PhoneConnected = true,
                        ErrorCode = null,
                        FinalTextLength = null
                    });
                    _logger.Protocol("authenticated_replay", parsed.MessageId, endpoint: endpoint);
                }

                return Ack(parsed.MessageId, "ignored_duplicate", "none");
            }

            var expected = (_lastSequence.TryGetValue(parsed.SessionId, out var sequenceState) ? sequenceState.Sequence : 0) + 1;
            if (parsed.Sequence != expected)
            {
                return Fail("OUT_OF_ORDER", true, parsed.MessageId, endpoint);
            }

            if (parsed.Type == "auth")
            {
                if (!Authenticate(parsed.Payload, out var authMethod))
                {
                    return Fail("UNAUTHORIZED", false, parsed.MessageId, endpoint);
                }

                connection.Authenticated = true;
                connection.AuthMethod = authMethod;
                connection.SessionId = parsed.SessionId;
                Remember(parsed);
                _state.Update(current => current with
                {
                    Status = BridgeStatus.Connected,
                    PhoneConnected = true,
                    ErrorCode = null,
                    FinalTextLength = null
                });
                _logger.Protocol("authenticated", parsed.MessageId, durationMs: stopwatch.ElapsedMilliseconds, endpoint: endpoint);
                return Ack(parsed.MessageId, "applied", "authenticated");
            }

            var result = Route(parsed, connection, endpoint, stopwatch.ElapsedMilliseconds);
            if (result.ErrorCode is null or "UNSAFE_ACTION" || parsed.Type is "text.final" or "command.enter" or "command.delete_last") Remember(parsed);
            return result;
        }
    }

    private ProtocolProcessResult Route(ParsedEnvelope message, ProtocolConnectionContext connection, string? endpoint, long durationMs)
    {
        switch (message.Type)
        {
            case "hello":
                if (!HasExactProperties(message.Payload, "role", "appVersion", "supportedProtocolVersions")) return Fail("INVALID_MESSAGE", false, message.MessageId, endpoint);
                return Ack(message.MessageId, "accepted", "none");
            case "pair.request":
                if (connection.AuthMethod != "pairing-token") return Fail("UNAUTHORIZED", false, message.MessageId, endpoint);
                return new ProtocolProcessResult([
                    new ProtocolResponse("ack", message.MessageId, Status: "applied", Effect: "pairing_accepted"),
                    new ProtocolResponse("pair.accept", message.MessageId, PairingId: Guid.NewGuid(), PairingToken: _longTermToken)
                ]);
            case "pair.accept":
                return Fail("INVALID_MESSAGE", false, message.MessageId, endpoint);
            case "recording.started":
                _state.Update(current => current with { Status = BridgeStatus.Recording, FinalTextLength = null, ErrorCode = null, ErrorReason = null });
                _logger.Protocol("recording_started", message.MessageId, durationMs: durationMs, endpoint: endpoint);
                return Ack(message.MessageId, "accepted", "status_updated");
            case "recording.stopped":
                _state.Update(current => current with { Status = BridgeStatus.Recognizing, FinalTextLength = null, ErrorCode = null, ErrorReason = null });
                _logger.Protocol("recording_stopped", message.MessageId, durationMs: durationMs, endpoint: endpoint);
                return Ack(message.MessageId, "accepted", "status_updated");
            case "stt.partial":
                _logger.Protocol("partial_preview", message.MessageId, textLength: TextLength(message.Payload), durationMs: durationMs, endpoint: endpoint);
                return Ack(message.MessageId, "accepted", "preview_updated");
            case "text.final":
                TryGuid(message.Payload, "utteranceId", out var utteranceId);
                if (_seenUtterances.ContainsKey(utteranceId))
                {
                    _logger.Protocol("final_duplicate_ignored", message.MessageId, textLength: TextLength(message.Payload), durationMs: durationMs, endpoint: endpoint);
                    return Ack(message.MessageId, "ignored_duplicate", "none");
                }
                var length = TextLength(message.Payload);
                _seenUtterances[utteranceId] = DateTimeOffset.UtcNow;
                _utteranceOrder.Enqueue(utteranceId);
                Trim(_seenUtterances, _utteranceOrder);
                _state.Update(current => current with { Status = BridgeStatus.FinalTextReceived, FinalTextLength = length, ErrorCode = null, ErrorReason = null });
                _logger.Protocol("final_received", message.MessageId, textLength: length, durationMs: durationMs, endpoint: endpoint);
                var inserted = _focusedInput.InsertFinal(message.MessageId, message.Payload.GetProperty("text").GetString()!, message.SentAt);
                if (!inserted.Success) return Fail(inserted.ErrorCode ?? "INTERNAL_ERROR", false, message.MessageId, endpoint, inserted.ErrorReason);
                return Ack(message.MessageId, "applied", inserted.Effect);
            case "command.enter":
                TryGuid(message.Payload, "gestureId", out var enterGestureId);
                if (!RememberGesture(enterGestureId)) return Ack(message.MessageId, "ignored_duplicate", "none");
                var entered = _focusedInput.Enter(message.MessageId, message.SentAt);
                return entered.Success
                    ? Ack(message.MessageId, "applied", entered.Effect)
                    : Fail(entered.ErrorCode ?? "INTERNAL_ERROR", false, message.MessageId, endpoint, entered.ErrorReason);
            case "command.delete_last":
                TryGuid(message.Payload, "gestureId", out var deleteGestureId);
                if (!RememberGesture(deleteGestureId)) return Ack(message.MessageId, "ignored_duplicate", "none");
                TryGuid(message.Payload, "targetMessageId", out var targetMessageId);
                var deleted = _focusedInput.DeleteLast(message.MessageId, targetMessageId, message.SentAt);
                return deleted.Success
                    ? Ack(message.MessageId, "applied", deleted.Effect)
                    : Fail(deleted.ErrorCode ?? "INTERNAL_ERROR", false, message.MessageId, endpoint, deleted.ErrorReason);
            case "ack":
                return ProtocolProcessResult.Empty;
            case "error":
                TryString(message.Payload, "code", out var peerCode);
                _state.Update(current => current with { Status = BridgeStatus.Error, ErrorCode = peerCode, FinalTextLength = null });
                _logger.Security("peer_error", peerCode!, message.MessageId, endpoint);
                return ProtocolProcessResult.Empty;
            case "ping":
                TryGuid(message.Payload, "pingId", out var pingId);
                connection.LastHeartbeatUtc = DateTimeOffset.UtcNow;
                _state.Update(current => current with { LastHeartbeatUtc = DateTimeOffset.UtcNow });
                return new ProtocolProcessResult([new ProtocolResponse("pong", message.MessageId, PingId: pingId)]);
            case "pong":
                TryGuid(message.Payload, "pingId", out var pongPingId);
                TryGuid(message.Payload, "pingMessageId", out var pongMessageId);
                if (
                    connection.PendingPingId != pongPingId ||
                    connection.PendingPingMessageId != pongMessageId) return Fail("INVALID_MESSAGE", false, message.MessageId, endpoint);
                connection.LastHeartbeatUtc = DateTimeOffset.UtcNow;
                connection.PendingPingId = null;
                connection.PendingPingMessageId = null;
                connection.PendingPingSentAtUtc = null;
                connection.MissedHeartbeats = 0;
                _state.Update(current => current with { LastHeartbeatUtc = DateTimeOffset.UtcNow });
                return ProtocolProcessResult.Empty;
            default:
                return Fail("INVALID_MESSAGE", false, message.MessageId, endpoint);
        }

    }

    private bool Authenticate(JsonElement payload, out string? acceptedMethod)
    {
        acceptedMethod = null;
        TryString(payload, "method", out var method);
        TryString(payload, "token", out var token);
        var accepted = method switch
        {
            "paired-token" => PairingCodeService.FixedTimeEquals(_longTermToken, token!),
            "pairing-token" => _pairingCodes.TryConsume(token!),
            _ => false
        };
        if (accepted) acceptedMethod = method;
        return accepted;
    }

    private void Remember(ParsedEnvelope message)
    {
        _seen[message.MessageId] = new SeenMessage(message.Fingerprint, DateTimeOffset.UtcNow);
        _seenOrder.Enqueue(message.MessageId);
        _lastSequence[message.SessionId] = new SequenceState(message.Sequence, DateTimeOffset.UtcNow);
        while (_seen.Count > _limits.DedupeCacheEntries && _seenOrder.TryDequeue(out var oldest)) _seen.Remove(oldest);
        while (_lastSequence.Count > _limits.DedupeCacheEntries)
        {
            var oldestSession = _lastSequence.MinBy(entry => entry.Value.SeenAt).Key;
            _lastSequence.Remove(oldestSession);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        var threshold = now - _limits.CacheTtl;
        while (_seenOrder.TryPeek(out var id) && _seen.TryGetValue(id, out var seen) && seen.SeenAt < threshold)
        {
            _seenOrder.Dequeue();
            _seen.Remove(id);
        }
        while (_utteranceOrder.TryPeek(out var utteranceId) && _seenUtterances.TryGetValue(utteranceId, out var seenAt) && seenAt < threshold)
        {
            _utteranceOrder.Dequeue();
            _seenUtterances.Remove(utteranceId);
        }
        while (_gestureOrder.TryPeek(out var gestureId) && _seenGestures.TryGetValue(gestureId, out var gestureSeenAt) && gestureSeenAt < threshold)
        {
            _gestureOrder.Dequeue();
            _seenGestures.Remove(gestureId);
        }
        foreach (var sessionId in _lastSequence.Where(entry => entry.Value.SeenAt < threshold).Select(entry => entry.Key).ToArray())
        {
            _lastSequence.Remove(sessionId);
        }
    }

    private void Trim(Dictionary<Guid, DateTimeOffset> cache, Queue<Guid> order)
    {
        while (cache.Count > _limits.DedupeCacheEntries && order.TryDequeue(out var oldest)) cache.Remove(oldest);
    }

    private bool RememberGesture(Guid gestureId)
    {
        if (_seenGestures.ContainsKey(gestureId)) return false;
        _seenGestures[gestureId] = DateTimeOffset.UtcNow;
        _gestureOrder.Enqueue(gestureId);
        Trim(_seenGestures, _gestureOrder);
        return true;
    }

    private ProtocolProcessResult Fail(string code, bool retryable, Guid? relatedMessageId, string? endpoint, string? reason = null)
    {
        _logger.Security("protocol_rejected", code, relatedMessageId, endpoint);
        return new ProtocolProcessResult(
            [new ProtocolResponse("error", relatedMessageId ?? Guid.NewGuid(), ErrorCode: code, ErrorReason: reason, Retryable: retryable)],
            code);
    }

    private static ProtocolProcessResult Ack(Guid id, string status, string effect) =>
        new([new ProtocolResponse("ack", id, Status: status, Effect: effect)]);

    private static ParsedEnvelope? Parse(string json, out string? errorCode)
    {
        errorCode = "INVALID_MESSAGE";
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (!HasExactProperties(root, "protocolVersion", "messageId", "sessionId", "sequence", "sentAt", "type", "payload") ||
                !root.TryGetProperty("protocolVersion", out var versionElement) || !versionElement.TryGetInt32(out var version)) return null;
            if (version != 1)
            {
                errorCode = "VERSION_MISMATCH";
                return null;
            }
            if (!TryGuid(root, "messageId", out var messageId) || !TryGuid(root, "sessionId", out var sessionId) ||
                !root.TryGetProperty("sequence", out var sequenceElement) || !sequenceElement.TryGetInt64(out var sequence) || sequence is < 1 or > 9_007_199_254_740_991 ||
                !TryString(root, "sentAt", out var sentAtText) || !TryParseUtc(sentAtText!, out var sentAt) ||
                !TryString(root, "type", out var type) || !MessageTypes.Contains(type!) ||
                !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return null;
            var canonical = Canonical(root);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
            errorCode = null;
            return new ParsedEnvelope(version, messageId, sessionId, sequence, sentAt, type!, payload.Clone(), fingerprint);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? ValidateSyntax(string json, int maxMessageBytes = 65_536)
    {
        if (Encoding.UTF8.GetByteCount(json) > maxMessageBytes) return "INVALID_MESSAGE";
        var parsed = Parse(json, out var errorCode);
        if (parsed is null) return errorCode ?? "INVALID_MESSAGE";
        return ValidatePayload(parsed.Type, parsed.Payload) ? null : "INVALID_MESSAGE";
    }

    private static bool ValidRecording(JsonElement payload, string timeName) =>
        HasExactProperties(payload, "utteranceId", timeName) && HasGuid(payload, "utteranceId") && HasUtc(payload, timeName);

    private static bool ValidStopped(JsonElement payload) =>
        HasExactProperties(payload, "utteranceId", "stoppedAt", "reason") && HasGuid(payload, "utteranceId") && HasUtc(payload, "stoppedAt") &&
        TryString(payload, "reason", out var reason) && reason is "released" or "user_stopped" or "cancelled" or "capture_error";

    private static bool ValidPartial(JsonElement payload) =>
        HasExactProperties(payload, "utteranceId", "text", "language", "revision") && HasGuid(payload, "utteranceId") &&
        TryString(payload, "text", out var text) && ScalarLength(text!) <= 8192 && ValidLanguage(payload) &&
        payload.TryGetProperty("revision", out var revision) && revision.TryGetInt64(out var revisionValue) && revisionValue >= 1;

    private static bool ValidFinal(JsonElement payload) =>
        HasExactProperties(payload, "utteranceId", "text", "language") && HasGuid(payload, "utteranceId") &&
        TryString(payload, "text", out var text) && ScalarLength(text!) <= 32768 && !string.IsNullOrWhiteSpace(text) && ValidLanguage(payload);

    private static bool ValidLanguage(JsonElement payload) =>
        TryString(payload, "language", out var language) && Regex.IsMatch(language!, "^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})*$", RegexOptions.CultureInvariant);

    private static bool ValidatePayload(string type, JsonElement payload) => type switch
    {
        "hello" => HasExactProperties(payload, "role", "appVersion", "supportedProtocolVersions") &&
                   TryString(payload, "role", out var role) && role == "even-hub-plugin" &&
                   TryString(payload, "appVersion", out var appVersion) && appVersion!.Length is >= 1 and <= 64 &&
                   payload.TryGetProperty("supportedProtocolVersions", out var versions) && versions.ValueKind == JsonValueKind.Array &&
                   versions.GetArrayLength() is >= 1 and <= 16 && versions.EnumerateArray().All(item => item.TryGetInt32(out var version) && version >= 1) &&
                   versions.EnumerateArray().Select(item => item.GetInt32()).Distinct().Count() == versions.GetArrayLength(),
        "auth" => HasExactProperties(payload, "method", "token") &&
                  TryString(payload, "method", out var method) && method is "paired-token" or "pairing-token" &&
                  TryString(payload, "token", out var token) && token!.Length is >= 32 and <= 256 && Regex.IsMatch(token, "^[A-Za-z0-9._~-]+$", RegexOptions.CultureInvariant),
        "pair.request" => HasExactProperties(payload, "clientInstanceId", "clientName") && HasGuid(payload, "clientInstanceId") &&
                          TryString(payload, "clientName", out var clientName) && clientName!.Length is >= 1 and <= 80 && !string.IsNullOrWhiteSpace(clientName),
        "pair.accept" => HasExactProperties(payload, "pairingId", "pairingToken", "acceptedAt") && HasGuid(payload, "pairingId") &&
                         TryString(payload, "pairingToken", out var pairingToken) && pairingToken!.Length is >= 32 and <= 256 && Regex.IsMatch(pairingToken, "^[A-Za-z0-9._~-]+$", RegexOptions.CultureInvariant) && HasUtc(payload, "acceptedAt"),
        "recording.started" => ValidRecording(payload, "startedAt"),
        "recording.stopped" => ValidStopped(payload),
        "stt.partial" => ValidPartial(payload),
        "text.final" => ValidFinal(payload),
        "command.enter" => HasExactProperties(payload, "gesture", "gestureId") && HasGuid(payload, "gestureId") &&
                           TryString(payload, "gesture", out var enterGesture) && enterGesture == "confirmed_double_press",
        "command.delete_last" => HasExactProperties(payload, "gesture", "gestureId", "targetMessageId", "strategy") && HasGuid(payload, "gestureId") && HasGuid(payload, "targetMessageId") &&
                                 TryString(payload, "gesture", out var deleteGesture) && deleteGesture == "double_press" &&
                                 TryString(payload, "strategy", out var strategy) && strategy == "exact_last_insertion",
        "ack" => HasExactProperties(payload, "acknowledgedMessageId", "status", "effect") && HasGuid(payload, "acknowledgedMessageId") &&
                 TryString(payload, "status", out var status) && status is "accepted" or "applied" or "ignored_duplicate" or "rejected" &&
                 TryString(payload, "effect", out var effect) && effect is "none" or "authenticated" or "pairing_accepted" or "status_updated" or "preview_updated" or "text_inserted" or "enter_executed" or "delete_executed",
        "error" => HasAllowedAndRequiredProperties(payload, ["code", "message", "retryable", "relatedMessageId"], ["code", "message", "retryable"]) &&
                   TryString(payload, "code", out var errorCode) && errorCode is "UNAUTHORIZED" or "VERSION_MISMATCH" or "INVALID_MESSAGE" or "OUT_OF_ORDER" or "DUPLICATE" or "UNSAFE_ACTION" or "STT_FAILED" or "FOCUS_CHANGED" or "INTERNAL_ERROR" &&
                   TryString(payload, "message", out var errorMessage) && errorMessage!.Length is >= 1 and <= 256 && !string.IsNullOrWhiteSpace(errorMessage) &&
                   payload.TryGetProperty("retryable", out var retryable) && retryable.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                   (!payload.TryGetProperty("relatedMessageId", out _) || HasGuid(payload, "relatedMessageId")),
        "ping" => HasExactProperties(payload, "pingId") && HasGuid(payload, "pingId"),
        "pong" => HasExactProperties(payload, "pingId", "pingMessageId") && HasGuid(payload, "pingId") && HasGuid(payload, "pingMessageId"),
        _ => false
    };

    private static int TextLength(JsonElement payload) => ScalarLength(payload.GetProperty("text").GetString()!);
    private static int ScalarLength(string value) => value.EnumerateRunes().Count();
    private static bool HasGuid(JsonElement element, string name) => TryGuid(element, name, out _);
    private static bool TryGuid(JsonElement element, string name, out Guid value)
    {
        value = Guid.Empty;
        return element.TryGetProperty(name, out var property) &&
               property.ValueKind == JsonValueKind.String &&
               Guid.TryParseExact(property.GetString(), "D", out value);
    }
    private static bool HasUtc(JsonElement element, string name) =>
        TryString(element, name, out var value) && TryParseUtc(value!, out _);

    private static bool TryParseUtc(string value, out DateTimeOffset parsed) => DateTimeOffset.TryParseExact(
            value,
            ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out parsed);
    private static bool TryString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString();
        return value is not null;
    }

    private static bool HasExactProperties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var expectedSet = expected.ToHashSet(StringComparer.Ordinal);
        var actual = element.EnumerateObject().Select(property => property.Name).ToArray();
        return actual.Length == expectedSet.Count && actual.All(expectedSet.Contains);
    }

    private static bool HasAllowedAndRequiredProperties(JsonElement element, string[] allowed, string[] required)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var allowedSet = allowed.ToHashSet(StringComparer.Ordinal);
        var actual = element.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        return actual.All(allowedSet.Contains) && required.All(actual.Contains);
    }

    private static string Canonical(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(',', element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal).Select(property => JsonSerializer.Serialize(property.Name) + ":" + Canonical(property.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(',', element.EnumerateArray().Select(Canonical)) + "]",
        _ => element.GetRawText()
    };
}
