using System.Diagnostics;
using System.Globalization;

namespace EvenVoiceBridge.Core;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed record ForegroundWindow(
    nint Handle,
    int ProcessId,
    string ProcessName,
    string WindowTitle,
    nint FocusedControlHandle = 0);

public interface IForegroundWindowService
{
    ForegroundWindow? GetForegroundWindow();
}

public static class InputErrorReasons
{
    public const string TextEmpty = "TEXT_EMPTY";
    public const string TextTooLong = "TEXT_TOO_LONG";
    public const string MessageExpired = "MESSAGE_EXPIRED";
    public const string InputPaused = "INPUT_PAUSED";
    public const string NoForegroundTarget = "NO_FOREGROUND_TARGET";
    public const string BlockedApplication = "BLOCKED_APPLICATION";
    public const string SafeTestTargetNotFocused = "SAFE_TEST_TARGET_NOT_FOCUSED";
    public const string SendInputRejected = "SEND_INPUT_REJECTED";
    public const string FocusChangedDuringAction = "FOCUS_CHANGED_DURING_ACTION";
    public const string DeleteTargetUnavailable = "DELETE_TARGET_UNAVAILABLE";
    public const string DeleteWindowExpired = "DELETE_WINDOW_EXPIRED";
    public const string DeleteApplicationUnverified = "DELETE_APPLICATION_UNVERIFIED";
}

public sealed record InjectionResult(bool Success, string? ErrorCode = null, string? ErrorReason = null)
{
    public static InjectionResult Applied { get; } = new(true);
    public static InjectionResult Failed(string errorCode = "INTERNAL_ERROR", string? errorReason = null) => new(false, errorCode, errorReason);
}

public interface ITextInjectionStrategy
{
    string Name { get; }
    InjectionResult InsertText(string text);
}

public interface IFixedInputActionService
{
    InjectionResult PressEnterOnce();
    InjectionResult PressBackspace(int graphemeClusterCount);
    InjectionResult PasteOnce();
}

public interface IClipboardService
{
    InjectionResult PasteWithTemporaryText(string text, Func<InjectionResult> pasteAction);
}

public interface ISafeTestTargetRegistry
{
    nint WindowHandle { get; }
}

public interface IDeletionCompatibilityPolicy
{
    bool CanDelete(ForegroundWindow target, bool safeTestMode);
}

public sealed class VerifiedDeletionCompatibilityPolicy : IDeletionCompatibilityPolicy
{
    // Real applications remain manual-only until their behavior is recorded in the compatibility matrix.
    public bool CanDelete(ForegroundWindow target, bool safeTestMode) => safeTestMode;
}

public sealed class SafeTestTargetRegistry : ISafeTestTargetRegistry
{
    private long _windowHandle;

    public nint WindowHandle => (nint)Interlocked.Read(ref _windowHandle);

    public void Set(nint handle) => Interlocked.Exchange(ref _windowHandle, (long)handle);
}

public enum TextInjectionStrategy
{
    UnicodeSendInput,
    ClipboardPaste
}

public sealed record FocusedInputOptions(
    bool Paused = false,
    bool SafeTestMode = true,
    bool AllowMultiline = false,
    TextInjectionStrategy Strategy = TextInjectionStrategy.UnicodeSendInput,
    int MaxTextElements = 32_768,
    TimeSpan? MaximumMessageAge = null,
    TimeSpan? DeleteWindow = null,
    IReadOnlySet<string>? BlockedProcesses = null)
{
    public TimeSpan MessageAgeLimit => MaximumMessageAge ?? TimeSpan.FromSeconds(15);
    public TimeSpan DeleteAgeLimit => DeleteWindow ?? TimeSpan.FromSeconds(30);
    public IReadOnlySet<string> ProcessBlacklist => BlockedProcesses ?? DefaultBlockedProcesses;

    public static IReadOnlySet<string> DefaultBlockedProcesses { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "1Password", "Bitwarden", "consent", "CredentialUIBroker", "KeePass", "KeePassXC", "LockApp", "LogonUI"
    };
}

public sealed class FocusedInputPolicy(FocusedInputOptions initial)
{
    private readonly object _gate = new();
    private FocusedInputOptions _current = initial;

    public FocusedInputOptions Current
    {
        get { lock (_gate) return _current; }
    }

    public void Update(FocusedInputOptions options)
    {
        if (options.MaxTextElements is < 1 or > 32_768) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MessageAgeLimit <= TimeSpan.Zero || options.DeleteAgeLimit <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        lock (_gate) _current = options;
    }

    public bool TogglePaused()
    {
        lock (_gate)
        {
            _current = _current with { Paused = !_current.Paused };
            return _current.Paused;
        }
    }
}

public sealed record LastVoiceInsertion(
    string Text,
    int GraphemeClusterCount,
    nint WindowHandle,
    int ProcessId,
    string ProcessName,
    DateTimeOffset InsertedAtUtc,
    Guid MessageId,
    bool HasBeenSent,
    bool IsInvalidated,
    bool IsDeleted);

public sealed record FocusedInputResult(
    bool Success,
    string Effect,
    string? ErrorCode = null,
    string? TargetApplication = null,
    string? ErrorReason = null)
{
    public static FocusedInputResult Applied(string effect, string targetApplication) => new(true, effect, TargetApplication: targetApplication);
    public static FocusedInputResult Rejected(string errorCode, string? targetApplication = null, string? errorReason = null) =>
        new(false, "none", errorCode, targetApplication, errorReason);
}

public interface IFocusedInputService
{
    FocusedInputResult InsertFinal(Guid messageId, string text, DateTimeOffset sentAtUtc);
    FocusedInputResult Enter(Guid messageId, DateTimeOffset sentAtUtc);
    FocusedInputResult DeleteLast(Guid messageId, Guid targetMessageId, DateTimeOffset sentAtUtc);
    LastVoiceInsertion? LastInsertion { get; }
}

public sealed class RejectingFocusedInputService : IFocusedInputService
{
    public static RejectingFocusedInputService Instance { get; } = new();
    public LastVoiceInsertion? LastInsertion => null;
    public FocusedInputResult InsertFinal(Guid messageId, string text, DateTimeOffset sentAtUtc) => FocusedInputResult.Rejected("UNSAFE_ACTION");
    public FocusedInputResult Enter(Guid messageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Rejected("UNSAFE_ACTION");
    public FocusedInputResult DeleteLast(Guid messageId, Guid targetMessageId, DateTimeOffset sentAtUtc) => FocusedInputResult.Rejected("UNSAFE_ACTION");
}

public sealed class ClipboardTextInjectionStrategy(IClipboardService clipboard, IFixedInputActionService fixedActions) : ITextInjectionStrategy
{
    public string Name => "ClipboardPaste";

    public InjectionResult InsertText(string text) => clipboard.PasteWithTemporaryText(text, fixedActions.PasteOnce);
}

public sealed class FocusedInputService : IFocusedInputService
{
    private readonly object _gate = new();
    private readonly IForegroundWindowService _foreground;
    private readonly ITextInjectionStrategy _unicodeStrategy;
    private readonly ITextInjectionStrategy _clipboardStrategy;
    private readonly IFixedInputActionService _fixedActions;
    private readonly IClock _clock;
    private readonly FocusedInputPolicy _policy;
    private readonly ISafeTestTargetRegistry _safeTarget;
    private readonly IDeletionCompatibilityPolicy _deletionCompatibility;
    private readonly BridgeStateStore _state;
    private readonly IBridgeLogger _logger;
    private LastVoiceInsertion? _lastInsertion;

    public FocusedInputService(
        IForegroundWindowService foreground,
        ITextInjectionStrategy unicodeStrategy,
        ITextInjectionStrategy clipboardStrategy,
        IFixedInputActionService fixedActions,
        IClock clock,
        FocusedInputPolicy policy,
        ISafeTestTargetRegistry safeTarget,
        IDeletionCompatibilityPolicy deletionCompatibility,
        BridgeStateStore state,
        IBridgeLogger logger)
    {
        _foreground = foreground;
        _unicodeStrategy = unicodeStrategy;
        _clipboardStrategy = clipboardStrategy;
        _fixedActions = fixedActions;
        _clock = clock;
        _policy = policy;
        _safeTarget = safeTarget;
        _deletionCompatibility = deletionCompatibility;
        _state = state;
        _logger = logger;
    }

    public LastVoiceInsertion? LastInsertion
    {
        get { lock (_gate) return _lastInsertion; }
    }

    public FocusedInputResult InsertFinal(Guid messageId, string text, DateTimeOffset sentAtUtc)
    {
        var stopwatch = Stopwatch.StartNew();
        lock (_gate)
        {
            var options = _policy.Current;
            if (string.IsNullOrWhiteSpace(text)) return Reject("INVALID_MESSAGE", messageId, reason: InputErrorReasons.TextEmpty);
            if (TextElementCount(text) > options.MaxTextElements) return Reject("INVALID_MESSAGE", messageId, reason: InputErrorReasons.TextTooLong);
            if (IsExpired(sentAtUtc, options.MessageAgeLimit)) return Reject("INVALID_MESSAGE", messageId, reason: InputErrorReasons.MessageExpired);
            var targetResult = ResolveSafeTarget(options, messageId);
            if (targetResult.Result is not null) return targetResult.Result;
            var target = targetResult.Target!;
            var normalized = options.AllowMultiline ? text : NormalizeToSingleLine(text);
            _state.Update(current => current with { Status = BridgeStatus.Inserting, TargetApplication = target.ProcessName, ErrorCode = null, ErrorReason = null });
            var strategy = options.Strategy == TextInjectionStrategy.ClipboardPaste ? _clipboardStrategy : _unicodeStrategy;
            var injected = strategy.InsertText(normalized);
            if (!injected.Success) return Reject(injected.ErrorCode ?? "INTERNAL_ERROR", messageId, target.ProcessName, injected.ErrorReason);
            if (!SameForeground(target)) return Reject("FOCUS_CHANGED", messageId, target.ProcessName, InputErrorReasons.FocusChangedDuringAction);
            _lastInsertion = new LastVoiceInsertion(
                normalized,
                TextElementCount(normalized),
                target.Handle,
                target.ProcessId,
                target.ProcessName,
                _clock.UtcNow,
                messageId,
                HasBeenSent: false,
                IsInvalidated: false,
                IsDeleted: false);
            _state.Update(current => current with
            {
                Status = BridgeStatus.Inserted,
                FinalTextLength = TextElementCount(normalized),
                TargetApplication = target.ProcessName,
                ErrorCode = null,
                ErrorReason = null
            });
            _logger.Action("text_inserted", messageId, TextElementCount(normalized), stopwatch.ElapsedMilliseconds, target.ProcessName);
            return FocusedInputResult.Applied("text_inserted", target.ProcessName);
        }
    }

    public FocusedInputResult Enter(Guid messageId, DateTimeOffset sentAtUtc)
    {
        var stopwatch = Stopwatch.StartNew();
        lock (_gate)
        {
            var options = _policy.Current;
            if (IsExpired(sentAtUtc, options.MessageAgeLimit)) return Reject("INVALID_MESSAGE", messageId, reason: InputErrorReasons.MessageExpired);
            var targetResult = ResolveSafeTarget(options, messageId);
            if (targetResult.Result is not null) return targetResult.Result;
            var target = targetResult.Target!;
            _state.Update(current => current with { Status = BridgeStatus.ExecutingEnter, TargetApplication = target.ProcessName, ErrorCode = null, ErrorReason = null });
            var injected = _fixedActions.PressEnterOnce();
            if (!injected.Success) return Reject(injected.ErrorCode ?? "INTERNAL_ERROR", messageId, target.ProcessName, injected.ErrorReason);
            if (!SameForeground(target)) return Reject("FOCUS_CHANGED", messageId, target.ProcessName, InputErrorReasons.FocusChangedDuringAction);
            if (_lastInsertion is not null)
            {
                _lastInsertion = _lastInsertion with { HasBeenSent = true, IsInvalidated = true };
            }
            _state.Update(current => current with { Status = BridgeStatus.EnterExecuted, TargetApplication = target.ProcessName, ErrorCode = null, ErrorReason = null });
            _logger.Action("enter_executed", messageId, null, stopwatch.ElapsedMilliseconds, target.ProcessName);
            return FocusedInputResult.Applied("enter_executed", target.ProcessName);
        }
    }

    public FocusedInputResult DeleteLast(Guid messageId, Guid targetMessageId, DateTimeOffset sentAtUtc)
    {
        var stopwatch = Stopwatch.StartNew();
        lock (_gate)
        {
            var options = _policy.Current;
            if (IsExpired(sentAtUtc, options.MessageAgeLimit)) return Reject("INVALID_MESSAGE", messageId, reason: InputErrorReasons.MessageExpired);
            var targetResult = ResolveSafeTarget(options, messageId);
            if (targetResult.Result is not null) return targetResult.Result;
            var target = targetResult.Target!;
            var insertion = _lastInsertion;
            if (insertion is null || insertion.MessageId != targetMessageId || insertion.IsDeleted || insertion.IsInvalidated || insertion.HasBeenSent)
            {
                return Reject("UNSAFE_ACTION", messageId, target.ProcessName, InputErrorReasons.DeleteTargetUnavailable);
            }
            if (_clock.UtcNow - insertion.InsertedAtUtc > options.DeleteAgeLimit)
            {
                _lastInsertion = insertion with { IsInvalidated = true };
                return Reject("UNSAFE_ACTION", messageId, target.ProcessName, InputErrorReasons.DeleteWindowExpired);
            }
            if (target.Handle != insertion.WindowHandle || target.ProcessId != insertion.ProcessId)
            {
                return Reject("FOCUS_CHANGED", messageId, target.ProcessName, InputErrorReasons.FocusChangedDuringAction);
            }
            if (!_deletionCompatibility.CanDelete(target, options.SafeTestMode)) return Reject("UNSAFE_ACTION", messageId, target.ProcessName, InputErrorReasons.DeleteApplicationUnverified);
            _state.Update(current => current with { Status = BridgeStatus.Deleting, TargetApplication = target.ProcessName, ErrorCode = null, ErrorReason = null });
            var deleted = _fixedActions.PressBackspace(insertion.GraphemeClusterCount);
            if (!deleted.Success) return Reject(deleted.ErrorCode ?? "INTERNAL_ERROR", messageId, target.ProcessName, deleted.ErrorReason);
            if (!SameForeground(target)) return Reject("FOCUS_CHANGED", messageId, target.ProcessName, InputErrorReasons.FocusChangedDuringAction);
            _lastInsertion = insertion with { IsDeleted = true, IsInvalidated = true };
            _state.Update(current => current with { Status = BridgeStatus.Deleted, TargetApplication = target.ProcessName, ErrorCode = null, ErrorReason = null });
            _logger.Action("delete_executed", messageId, insertion.GraphemeClusterCount, stopwatch.ElapsedMilliseconds, target.ProcessName);
            return FocusedInputResult.Applied("delete_executed", target.ProcessName);
        }
    }

    public static string NormalizeToSingleLine(string text) => text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');

    public static int TextElementCount(string text)
    {
        var count = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) count++;
        return count;
    }

    private bool IsExpired(DateTimeOffset sentAtUtc, TimeSpan ageLimit)
    {
        var age = _clock.UtcNow - sentAtUtc;
        return age < TimeSpan.FromSeconds(-5) || age > ageLimit;
    }

    private (ForegroundWindow? Target, FocusedInputResult? Result) ResolveSafeTarget(FocusedInputOptions options, Guid messageId)
    {
        if (options.Paused) return (null, Reject("UNSAFE_ACTION", messageId, reason: InputErrorReasons.InputPaused));
        var target = _foreground.GetForegroundWindow();
        if (target is null || target.Handle == 0) return (null, Reject("FOCUS_CHANGED", messageId, reason: InputErrorReasons.NoForegroundTarget));
        if (options.ProcessBlacklist.Contains(target.ProcessName)) return (null, Reject("UNSAFE_ACTION", messageId, target.ProcessName, InputErrorReasons.BlockedApplication));
        if (options.SafeTestMode && (_safeTarget.WindowHandle == 0 || target.FocusedControlHandle != _safeTarget.WindowHandle))
        {
            return (null, Reject("UNSAFE_ACTION", messageId, target.ProcessName, InputErrorReasons.SafeTestTargetNotFocused));
        }
        return (target, null);
    }

    private bool SameForeground(ForegroundWindow expected)
    {
        var actual = _foreground.GetForegroundWindow();
        return actual is not null && actual.Handle == expected.Handle && actual.ProcessId == expected.ProcessId;
    }

    private FocusedInputResult Reject(string code, Guid messageId, string? target = null, string? reason = null)
    {
        _state.Update(current => current with { Status = BridgeStatus.Error, ErrorCode = code, ErrorReason = reason, TargetApplication = target });
        _logger.Action("input_action_rejected", messageId, null, null, target, code);
        return FocusedInputResult.Rejected(code, target, reason);
    }
}
