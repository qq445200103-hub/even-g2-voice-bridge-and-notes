using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EvenVoiceBridge.Core;

public interface IBridgeLogger : IDisposable
{
    void Protocol(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? endpoint = null);
    void Security(string eventName, string errorCode, Guid? messageId = null, string? endpoint = null);
    void Action(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? targetApplication = null, string? errorCode = null);
}

public static class EndpointRedactor
{
    private static readonly byte[] ProcessSalt = RandomNumberGenerator.GetBytes(32);

    public static string? Hash(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return null;
        using var hmac = new HMACSHA256(ProcessSalt);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(endpoint)))[..12];
    }
}

public sealed class RotatingBridgeLogger : IBridgeLogger
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly int _retainedFiles;
    private readonly string _activePath;

    public RotatingBridgeLogger(string directory, long maxBytes = 1_048_576, int retainedFiles = 5)
    {
        _directory = directory;
        _maxBytes = maxBytes;
        _retainedFiles = retainedFiles;
        _activePath = Path.Combine(directory, "voice-bridge.log");
        Directory.CreateDirectory(directory);
    }

    public void Protocol(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? endpoint = null) =>
        Write(new { at = DateTimeOffset.UtcNow, level = "information", eventName, messageId, textLength, durationMs, endpointHash = EndpointRedactor.Hash(endpoint) });

    public void Security(string eventName, string errorCode, Guid? messageId = null, string? endpoint = null) =>
        Write(new { at = DateTimeOffset.UtcNow, level = "warning", eventName, errorCode, messageId, endpointHash = EndpointRedactor.Hash(endpoint) });

    public void Action(string eventName, Guid? messageId = null, int? textLength = null, long? durationMs = null, string? targetApplication = null, string? errorCode = null) =>
        Write(new { at = DateTimeOffset.UtcNow, level = errorCode is null ? "information" : "warning", eventName, messageId, textLength, durationMs, targetApplication, errorCode });

    private void Write(object entry)
    {
        var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
        lock (_gate)
        {
            RotateIfNeeded(Encoding.UTF8.GetByteCount(line));
            File.AppendAllText(_activePath, line, Encoding.UTF8);
        }
    }

    private void RotateIfNeeded(int incomingBytes)
    {
        if (!File.Exists(_activePath) || new FileInfo(_activePath).Length + incomingBytes <= _maxBytes) return;
        for (var index = _retainedFiles - 1; index >= 1; index--)
        {
            var source = index == 1 ? _activePath : Path.Combine(_directory, $"voice-bridge.{index - 1}.log");
            var target = Path.Combine(_directory, $"voice-bridge.{index}.log");
            if (File.Exists(source)) File.Move(source, target, true);
        }
    }

    public void Dispose() { }
}
