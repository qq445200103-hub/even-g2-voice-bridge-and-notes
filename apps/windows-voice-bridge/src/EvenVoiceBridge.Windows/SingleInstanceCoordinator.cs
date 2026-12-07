namespace EvenVoiceBridge.Windows;

internal sealed class SingleInstanceCoordinator : IDisposable
{
    private const string DefaultInstanceName = "EvenVoiceBridge.Step03";
    private readonly Mutex? _mutex;
    private readonly EventWaitHandle? _activationEvent;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task? _listener;

    private SingleInstanceCoordinator(Mutex mutex, EventWaitHandle activationEvent, Action activate)
    {
        _mutex = mutex;
        _activationEvent = activationEvent;
        _listener = Task.Run(() => Listen(activate));
    }

    private SingleInstanceCoordinator() { }

    public bool IsPrimary => _mutex is not null;

    public static SingleInstanceCoordinator Acquire(Action activate, string? instanceName = null)
    {
        var safeInstanceName = instanceName ?? DefaultInstanceName;
        var mutexName = $"Local\\{safeInstanceName}.Singleton";
        var activationEventName = $"Local\\{safeInstanceName}.Activate";
        var mutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    using var existing = EventWaitHandle.OpenExisting(activationEventName);
                    existing.Set();
                    break;
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    Thread.Sleep(50);
                }
            }
            return new SingleInstanceCoordinator();
        }

        var activation = new EventWaitHandle(false, EventResetMode.AutoReset, activationEventName);
        return new SingleInstanceCoordinator(mutex, activation, activate);
    }

    private void Listen(Action activate)
    {
        var handles = new WaitHandle[] { _activationEvent!, _shutdown.Token.WaitHandle };
        while (WaitHandle.WaitAny(handles) == 0) activate();
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _listener?.GetAwaiter().GetResult();
        _activationEvent?.Dispose();
        if (_mutex is not null)
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
        _shutdown.Dispose();
    }
}
