using System.Text.Json;

namespace EvenVoiceBridge.Core;

public sealed record BridgeSettings(
    bool AllowLanConnections = false,
    bool FirewallNoticeConfirmed = false,
    int Port = 43127,
    bool SafeTestMode = true,
    bool AllowMultiline = false,
    TextInjectionStrategy InjectionStrategy = TextInjectionStrategy.UnicodeSendInput,
    int DeleteWindowSeconds = 30)
{
    public static bool IsValidPort(int port) => port is >= 1024 and <= 65535;
    public static bool IsValidDeleteWindow(int seconds) => seconds is >= 5 and <= 300;
}

public static class BridgePaths
{
    public static string UserDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EvenVoiceBridge");

    public static string SettingsFile => Path.Combine(UserDataDirectory, "settings.json");
    public static string TokenFile => Path.Combine(UserDataDirectory, "pairing-token.dat");
    public static string LogDirectory => Path.Combine(UserDataDirectory, "logs");
}

public sealed class BridgeSettingsStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public BridgeSettings Load()
    {
        if (!File.Exists(path)) return new BridgeSettings();
        try
        {
            var settings = JsonSerializer.Deserialize<BridgeSettings>(File.ReadAllText(path), JsonOptions);
            return settings is not null && BridgeSettings.IsValidPort(settings.Port) && BridgeSettings.IsValidDeleteWindow(settings.DeleteWindowSeconds)
                ? settings
                : new BridgeSettings();
        }
        catch (JsonException)
        {
            return new BridgeSettings();
        }
    }

    public void Save(BridgeSettings settings)
    {
        if (!BridgeSettings.IsValidPort(settings.Port)) throw new ArgumentOutOfRangeException(nameof(settings));
        if (!BridgeSettings.IsValidDeleteWindow(settings.DeleteWindowSeconds)) throw new ArgumentOutOfRangeException(nameof(settings));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, path, true);
    }
}
