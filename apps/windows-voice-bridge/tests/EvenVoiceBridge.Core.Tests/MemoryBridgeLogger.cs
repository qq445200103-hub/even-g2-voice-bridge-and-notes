using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Core.Tests;

internal sealed class MemoryBridgeLogger : IBridgeLogger
{
    private readonly List<string> _events = [];
    public string Joined => string.Join("\n", _events);

    public void Protocol(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? endpoint = null) =>
        _events.Add($"{eventName}|{messageId}|{textLength}|{durationMs}|{EndpointRedactor.Hash(endpoint)}");

    public void Security(string eventName, string errorCode, Guid? messageId = null, string? endpoint = null) =>
        _events.Add($"{eventName}|{errorCode}|{messageId}|{EndpointRedactor.Hash(endpoint)}");

    public void Action(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? targetApplication = null, string? errorCode = null) =>
        _events.Add($"{eventName}|{messageId}|{textLength}|{durationMs}|{targetApplication}|{errorCode}");

    public void Dispose() { }
}
