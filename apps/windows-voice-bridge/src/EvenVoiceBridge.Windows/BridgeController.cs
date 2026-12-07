using System.Diagnostics;
using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Windows;

internal sealed class BridgeController : IAsyncDisposable
{
    private readonly BridgeSettingsStore _settingsStore;
    private readonly INetworkBindingPolicy _networkPolicy;
    private readonly ProtocolV1Processor _processor;
    private readonly IBridgeLogger _logger;
    private readonly FocusedInputPolicy _inputPolicy;
    private BridgeWebSocketServer? _server;

    public BridgeController(
        BridgeSettingsStore settingsStore,
        INetworkBindingPolicy networkPolicy,
        ProtocolV1Processor processor,
        BridgeStateStore state,
        PairingCodeService pairingCodes,
        IBridgeLogger logger,
        FocusedInputPolicy inputPolicy)
    {
        _settingsStore = settingsStore;
        _networkPolicy = networkPolicy;
        _processor = processor;
        State = state;
        PairingCodes = pairingCodes;
        _logger = logger;
        _inputPolicy = inputPolicy;
        Settings = settingsStore.Load();
        ApplyInputSettings(Settings, paused: false);
    }

    public BridgeStateStore State { get; }
    public PairingCodeService PairingCodes { get; }
    public BridgeSettings Settings { get; private set; }

    public async Task StartAsync(BridgeSettings settings)
    {
        if (_server is not null) return;
        var decision = _networkPolicy.Resolve(settings.AllowLanConnections, settings.FirewallNoticeConfirmed);
        if (decision.BlockReason is not null) throw new BridgeStartException(decision.BlockReason);

        _settingsStore.Save(settings);
        Settings = settings;
        ApplyInputSettings(settings, _inputPolicy.Current.Paused);
        var server = new BridgeWebSocketServer(
            _processor,
            State,
            _logger,
            new BridgeServerOptions(
                Port: settings.Port,
                ListenAddresses: decision.Addresses,
                MaxConnections: 1,
                MaxMessageBytes: 65_536));
        try
        {
            await server.StartAsync();
            _server = server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        var server = _server;
        if (server is null) return;
        _server = null;
        await server.DisposeAsync();
    }

    public PairingCode GeneratePairingCode()
    {
        if (_server is null) throw new InvalidOperationException("请先启动服务。");
        return PairingCodes.Generate();
    }

    public IReadOnlyList<System.Net.IPAddress> GetPrivateLanAddresses() =>
        _networkPolicy.Resolve(true, true).Addresses.Where(address => !System.Net.IPAddress.IsLoopback(address)).ToArray();

    public static void OpenLogDirectory()
    {
        Directory.CreateDirectory(BridgePaths.LogDirectory);
        Process.Start(new ProcessStartInfo(BridgePaths.LogDirectory) { UseShellExecute = true });
    }

    public void ReportError(string eventName, string code) => _logger.Security(eventName, code);

    public bool TogglePaused()
    {
        var paused = _inputPolicy.TogglePaused();
        State.Update(current => current with { InputPaused = paused, ErrorCode = paused ? "UNSAFE_ACTION" : null });
        _logger.Action(paused ? "input_paused" : "input_resumed");
        return paused;
    }

    public void SetPaused(bool paused)
    {
        if (_inputPolicy.Current.Paused != paused) TogglePaused();
    }

    public void SaveInputSettings(BridgeSettings settings)
    {
        _settingsStore.Save(settings);
        Settings = settings;
        ApplyInputSettings(settings, _inputPolicy.Current.Paused);
    }

    private void ApplyInputSettings(BridgeSettings settings, bool paused)
    {
        _inputPolicy.Update(new FocusedInputOptions(
            Paused: paused,
            SafeTestMode: settings.SafeTestMode,
            AllowMultiline: settings.AllowMultiline,
            Strategy: settings.InjectionStrategy,
            DeleteWindow: TimeSpan.FromSeconds(settings.DeleteWindowSeconds)));
        State.Update(current => current with { InputPaused = paused, SafeTestMode = settings.SafeTestMode });
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _logger.Dispose();
    }
}

internal sealed class BridgeStartException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
