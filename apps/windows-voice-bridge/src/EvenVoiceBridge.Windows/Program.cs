using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Windows;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        StatusForm? form = null;
        var pendingActivation = 0;
        using var instance = SingleInstanceCoordinator.Acquire(() =>
        {
            Interlocked.Exchange(ref pendingActivation, 1);
            var target = form;
            if (target is not null && target.IsHandleCreated)
            {
                target.BeginInvoke(() =>
                {
                    Interlocked.Exchange(ref pendingActivation, 0);
                    target.ActivateFromSecondInstance();
                });
            }
        });
        if (!instance.IsPrimary) return;

        Directory.CreateDirectory(BridgePaths.UserDataDirectory);
        var state = new BridgeStateStore();
        var pairingCodes = new PairingCodeService();
        var logger = new RotatingBridgeLogger(BridgePaths.LogDirectory);
        var token = new ProtectedTokenStore(BridgePaths.TokenFile).LoadOrCreate();
        var settingsStore = new BridgeSettingsStore(BridgePaths.SettingsFile);
        var initialSettings = settingsStore.Load();
        var policy = new FocusedInputPolicy(new FocusedInputOptions(
            SafeTestMode: initialSettings.SafeTestMode,
            AllowMultiline: initialSettings.AllowMultiline,
            Strategy: initialSettings.InjectionStrategy,
            DeleteWindow: TimeSpan.FromSeconds(initialSettings.DeleteWindowSeconds)));
        var safeTarget = new SafeTestTargetRegistry();
        var sendInput = new SendInputService();
        using var clipboard = new StaClipboardService();
        var focusedInput = new FocusedInputService(
            new Win32ForegroundWindowService(),
            sendInput,
            new ClipboardTextInjectionStrategy(clipboard, sendInput),
            sendInput,
            new SystemClock(),
            policy,
            safeTarget,
            new VerifiedDeletionCompatibilityPolicy(),
            state,
            logger);
        var processor = new ProtocolV1Processor(token, pairingCodes, state, logger, focusedInput: focusedInput);
        var controller = new BridgeController(
            settingsStore,
            new WindowsPrivateNetworkBindingPolicy(),
            processor,
            state,
            pairingCodes,
            logger,
            policy);
        form = new StatusForm(controller, safeTarget);
        form.Shown += (_, _) =>
        {
            if (Interlocked.Exchange(ref pendingActivation, 0) == 1) form.ActivateFromSecondInstance();
        };
        Application.Run(form);
        controller.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
