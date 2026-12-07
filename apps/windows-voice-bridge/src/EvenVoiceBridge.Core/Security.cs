using System.Security.Cryptography;
using System.Text;

namespace EvenVoiceBridge.Core;

public sealed class ProtectedTokenStore(string path)
{
    private static readonly byte[] Entropy = "EvenVoiceBridge.PairingToken.v1"u8.ToArray();

    public string LoadOrCreate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            var protectedBytes = File.ReadAllBytes(path);
            var clearBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(clearBytes);
        }

        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var protectedToken = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(token),
            Entropy,
            DataProtectionScope.CurrentUser);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, protectedToken);
        File.Move(temporary, path, false);
        return token;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes)
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}

public sealed record PairingCode(string Value, DateTimeOffset ExpiresAtUtc);

public sealed class PairingCodeService(
    Func<DateTimeOffset>? clock = null,
    TimeSpan? lifetime = null)
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly TimeSpan _lifetime = lifetime ?? TimeSpan.FromMinutes(5);
    private PairingCode? _current;

    public PairingCode Generate()
    {
        lock (_gate)
        {
            _current = new PairingCode(Base64Url(RandomNumberGenerator.GetBytes(24)), _clock() + _lifetime);
            return _current;
        }
    }

    public bool TryConsume(string candidate)
    {
        lock (_gate)
        {
            if (_current is null || _current.ExpiresAtUtc < _clock()) return false;
            var valid = FixedTimeEquals(_current.Value, candidate);
            if (valid) _current = null;
            return valid;
        }
    }

    public static bool FixedTimeEquals(string expected, string candidate)
    {
        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(candidate);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes)
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}
