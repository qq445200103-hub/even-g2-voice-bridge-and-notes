using System.Net;

namespace EvenVoiceBridge.Core;

public enum BridgeStatus
{
    NotStarted,
    WaitingForPairing,
    Connected,
    Recording,
    Recognizing,
    FinalTextReceived,
    Inserting,
    Inserted,
    ExecutingEnter,
    EnterExecuted,
    Deleting,
    Deleted,
    Error
}

public sealed record BridgeSnapshot(
    BridgeStatus Status,
    bool ServiceRunning = false,
    bool PhoneConnected = false,
    int ProtocolVersion = 1,
    int Port = 43127,
    IReadOnlyList<IPAddress>? ListenAddresses = null,
    DateTimeOffset? LastHeartbeatUtc = null,
    int? FinalTextLength = null,
    string? ErrorCode = null,
    string? ErrorReason = null,
    string? TargetApplication = null,
    bool InputPaused = false,
    bool SafeTestMode = true)
{
    public IReadOnlyList<IPAddress> Addresses => ListenAddresses ?? [];
}

public sealed class BridgeStateStore
{
    private readonly object _gate = new();
    private BridgeSnapshot _current = new(BridgeStatus.NotStarted);

    public event EventHandler<BridgeSnapshot>? Changed;

    public BridgeSnapshot Current
    {
        get { lock (_gate) return _current; }
    }

    public void Update(Func<BridgeSnapshot, BridgeSnapshot> update)
    {
        BridgeSnapshot next;
        lock (_gate)
        {
            next = update(_current);
            _current = next;
        }

        Changed?.Invoke(this, next);
    }

    public void ServiceStarted(int port, IReadOnlyList<IPAddress> addresses) => Update(current => current with
    {
        Status = BridgeStatus.WaitingForPairing,
        ServiceRunning = true,
        PhoneConnected = false,
        Port = port,
        ListenAddresses = addresses,
        ErrorCode = null,
        ErrorReason = null,
        FinalTextLength = null,
        TargetApplication = null
    });

    public void ServiceStopped() => Update(current => current with
    {
        Status = BridgeStatus.NotStarted,
        ServiceRunning = false,
        PhoneConnected = false,
        ListenAddresses = [],
        ErrorCode = null,
        ErrorReason = null,
        FinalTextLength = null,
        TargetApplication = null
    });

    public void ClientDisconnected() => Update(current => current with
    {
        Status = current.ServiceRunning ? BridgeStatus.WaitingForPairing : BridgeStatus.NotStarted,
        PhoneConnected = false,
        FinalTextLength = null
    });
}
