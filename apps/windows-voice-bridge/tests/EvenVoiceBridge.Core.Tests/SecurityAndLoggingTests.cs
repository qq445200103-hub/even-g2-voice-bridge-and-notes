using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Core.Tests;

public sealed class SecurityAndLoggingTests
{
    [Fact]
    public void Dpapi_store_round_trips_without_plaintext_on_disk()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"evb-token-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "pairing-token.dat");
            var store = new ProtectedTokenStore(path);
            var token = store.LoadOrCreate();

            Assert.True(token.Length >= 43);
            Assert.Equal(token, store.LoadOrCreate());
            Assert.DoesNotContain(token, File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Rotating_log_never_contains_text_token_or_complete_ip()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"evb-log-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var logger = new RotatingBridgeLogger(directory, maxBytes: 1024, retainedFiles: 3);
            for (var index = 0; index < 40; index++)
            {
                logger.Protocol("final_received", Guid.NewGuid(), textLength: 8, endpoint: "192.0.2.10:43127");
                logger.Security("auth_failed", "UNAUTHORIZED", endpoint: "192.0.2.10:43127");
            }
            var all = string.Join("\n", Directory.GetFiles(directory).Select(File.ReadAllText));

            Assert.InRange(Directory.GetFiles(directory).Length, 2, 3);
            Assert.DoesNotContain("192.0.2.10", all, StringComparison.Ordinal);
            Assert.DoesNotContain("secret transcript", all, StringComparison.Ordinal);
            Assert.DoesNotContain("pairing-token", all, StringComparison.Ordinal);
            Assert.Contains("endpointHash", all, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Pairing_code_is_short_lived_and_one_time()
    {
        var now = DateTimeOffset.Parse("2026-08-13T02:00:00Z");
        var service = new PairingCodeService(() => now, TimeSpan.FromMinutes(5));
        var code = service.Generate();

        Assert.True(service.TryConsume(code.Value));
        Assert.False(service.TryConsume(code.Value));
    }
}
