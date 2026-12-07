using EvenVoiceBridge.Core;
using System.Runtime.InteropServices;

namespace EvenVoiceBridge.Core.Tests;

public sealed class FocusedInputServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 13, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Empty_and_overlong_final_text_are_rejected_without_injection()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false, MaxTextElements: 4));

        Assert.Equal("INVALID_MESSAGE", context.Service.InsertFinal(Guid.NewGuid(), " \r\n", Now).ErrorCode);
        Assert.Equal("INVALID_MESSAGE", context.Service.InsertFinal(Guid.NewGuid(), "12345", Now).ErrorCode);
        Assert.Empty(context.Text.Values);
        Assert.Equal(0, context.Actions.EnterCount);
    }

    [Theory]
    [InlineData("中文。", 3)]
    [InlineData("hello!", 6)]
    [InlineData("👨‍👩‍👧‍👦👍🏽！", 3)]
    public void Delete_uses_unicode_grapheme_clusters_for_chinese_english_emoji_and_punctuation(string text, int expectedBackspaces)
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false));
        var insertedId = Guid.NewGuid();
        Assert.True(context.Service.InsertFinal(insertedId, text, Now).Success);

        var result = context.Service.DeleteLast(Guid.NewGuid(), insertedId, Now);

        Assert.True(result.Success);
        Assert.Equal(expectedBackspaces, context.Actions.BackspaceCount);
        Assert.DoesNotContain("Ctrl+Z", context.Actions.Calls);
    }

    [Fact]
    public void Final_normalizes_newlines_and_never_presses_enter()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false));

        var result = context.Service.InsertFinal(Guid.NewGuid(), "第一行\r\n第二行\n第三行", Now);

        Assert.True(result.Success);
        Assert.Equal(["第一行 第二行 第三行"], context.Text.Values);
        Assert.Equal(0, context.Actions.EnterCount);
        Assert.DoesNotContain("Enter", context.Actions.Calls);
    }

    [Fact]
    public void Multiline_requires_an_explicit_option()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false, AllowMultiline: true));
        Assert.True(context.Service.InsertFinal(Guid.NewGuid(), "a\r\nb", Now).Success);
        Assert.Equal("a\r\nb", context.Text.Values.Single());
    }

    [Fact]
    public void Focus_change_during_injection_is_reported_and_no_deletion_record_is_kept()
    {
        var foreground = new FakeForeground();
        var text = new FakeTextStrategy(() => foreground.Current = foreground.Current! with { Handle = 99 });
        var context = Context(new FocusedInputOptions(SafeTestMode: false), foreground, text);

        var result = context.Service.InsertFinal(Guid.NewGuid(), "focus", Now);

        Assert.Equal("FOCUS_CHANGED", result.ErrorCode);
        Assert.Null(context.Service.LastInsertion);
    }

    [Fact]
    public void Messages_older_than_limit_are_rejected()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false, MaximumMessageAge: TimeSpan.FromSeconds(15)));
        Assert.Equal("INVALID_MESSAGE", context.Service.InsertFinal(Guid.NewGuid(), "old", Now.AddSeconds(-16)).ErrorCode);
        Assert.Empty(context.Text.Values);
    }

    [Fact]
    public void Delete_requires_same_window_and_unexpired_record()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false, DeleteWindow: TimeSpan.FromSeconds(30)));
        var insertedId = Guid.NewGuid();
        Assert.True(context.Service.InsertFinal(insertedId, "hello", Now).Success);

        context.Foreground.Current = context.Foreground.Current! with { Handle = 44 };
        Assert.Equal("FOCUS_CHANGED", context.Service.DeleteLast(Guid.NewGuid(), insertedId, Now).ErrorCode);
        context.Foreground.Current = context.Foreground.Current! with { Handle = 42 };
        context.Clock.UtcNow = Now.AddSeconds(31);
        Assert.Equal("UNSAFE_ACTION", context.Service.DeleteLast(Guid.NewGuid(), insertedId, Now.AddSeconds(31)).ErrorCode);
        Assert.Equal(0, context.Actions.BackspaceCount);
    }

    [Fact]
    public void Enter_invalidates_last_insertion_so_delete_cannot_remove_sent_content()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false));
        var insertedId = Guid.NewGuid();
        Assert.True(context.Service.InsertFinal(insertedId, "hello", Now).Success);
        Assert.True(context.Service.Enter(Guid.NewGuid(), Now).Success);

        Assert.Equal("UNSAFE_ACTION", context.Service.DeleteLast(Guid.NewGuid(), insertedId, Now).ErrorCode);
        Assert.Equal(1, context.Actions.EnterCount);
        Assert.Equal(0, context.Actions.BackspaceCount);
    }

    [Fact]
    public void A_new_voice_insertion_replaces_and_invalidates_the_previous_delete_target()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false));
        var oldMessageId = Guid.NewGuid();
        var newestMessageId = Guid.NewGuid();
        Assert.True(context.Service.InsertFinal(oldMessageId, "old", Now).Success);
        Assert.True(context.Service.InsertFinal(newestMessageId, "new", Now).Success);

        Assert.Equal("UNSAFE_ACTION", context.Service.DeleteLast(Guid.NewGuid(), oldMessageId, Now).ErrorCode);
        Assert.Equal(0, context.Actions.BackspaceCount);
        Assert.Equal(newestMessageId, context.Service.LastInsertion?.MessageId);
    }

    [Fact]
    public void Restart_has_no_persisted_last_insertion_to_delete()
    {
        var beforeRestart = Context(new FocusedInputOptions(SafeTestMode: false));
        var insertedId = Guid.NewGuid();
        Assert.True(beforeRestart.Service.InsertFinal(insertedId, "memory only", Now).Success);

        var afterRestart = Context(new FocusedInputOptions(SafeTestMode: false));
        Assert.Equal("UNSAFE_ACTION", afterRestart.Service.DeleteLast(Guid.NewGuid(), insertedId, Now).ErrorCode);
        Assert.Null(afterRestart.Service.LastInsertion);
    }

    [Fact]
    public void Paused_mode_keeps_all_input_actions_blocked()
    {
        var context = Context(new FocusedInputOptions(Paused: true, SafeTestMode: false));
        Assert.Equal("UNSAFE_ACTION", context.Service.InsertFinal(Guid.NewGuid(), "blocked", Now).ErrorCode);
        Assert.Equal("UNSAFE_ACTION", context.Service.Enter(Guid.NewGuid(), Now).ErrorCode);
        Assert.Equal("UNSAFE_ACTION", context.Service.DeleteLast(Guid.NewGuid(), Guid.NewGuid(), Now).ErrorCode);
        Assert.Empty(context.Text.Values);
        Assert.Empty(context.Actions.Calls);
    }

    [Fact]
    public void Safe_test_mode_only_allows_the_registered_test_control()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: true));
        context.SafeTarget.Set(88);
        Assert.Equal("UNSAFE_ACTION", context.Service.InsertFinal(Guid.NewGuid(), "blocked", Now).ErrorCode);

        context.Foreground.Current = context.Foreground.Current! with { FocusedControlHandle = 88 };
        Assert.True(context.Service.InsertFinal(Guid.NewGuid(), "allowed", Now).Success);
        Assert.Equal(["allowed"], context.Text.Values);
    }

    [Fact]
    public void Blacklisted_apps_are_blocked_even_outside_safe_test_mode()
    {
        var foreground = new FakeForeground { Current = new ForegroundWindow(42, 7, "KeePassXC", "Password") };
        var context = Context(new FocusedInputOptions(SafeTestMode: false), foreground);
        Assert.Equal("UNSAFE_ACTION", context.Service.Enter(Guid.NewGuid(), Now).ErrorCode);
        Assert.Empty(context.Actions.Calls);
    }

    [Fact]
    public void Unverified_application_delete_is_manual_only_and_never_ctrl_z()
    {
        var context = Context(new FocusedInputOptions(SafeTestMode: false), deletionPolicy: new VerifiedDeletionCompatibilityPolicy());
        var insertedId = Guid.NewGuid();
        Assert.True(context.Service.InsertFinal(insertedId, "hello", Now).Success);

        Assert.Equal("UNSAFE_ACTION", context.Service.DeleteLast(Guid.NewGuid(), insertedId, Now).ErrorCode);
        Assert.DoesNotContain(context.Actions.Calls, call => call is "Backspace" or "Ctrl+Z");
    }

    [Fact]
    public void Clipboard_strategy_propagates_a_bounded_lock_failure()
    {
        var clipboard = new FakeClipboard { Result = InjectionResult.Failed("INTERNAL_ERROR") };
        var actions = new FakeFixedActions();
        var strategy = new ClipboardTextInjectionStrategy(clipboard, actions);

        Assert.Equal("INTERNAL_ERROR", strategy.InsertText("secret").ErrorCode);
        Assert.Equal(1, clipboard.Attempts);
        Assert.Equal(0, actions.PasteCount);
    }

    [Fact]
    public void Clipboard_lock_competition_stops_after_five_attempts()
    {
        var attempts = 0;
        var waits = 0;

        var result = BoundedClipboardRetry.TryExecute(
            () => { attempts++; throw new ExternalException("clipboard is locked"); },
            maximumAttempts: 5,
            () => waits++);

        Assert.False(result);
        Assert.Equal(5, attempts);
        Assert.Equal(4, waits);
    }

    private static TestContext Context(
        FocusedInputOptions options,
        FakeForeground? foreground = null,
        FakeTextStrategy? text = null,
        IDeletionCompatibilityPolicy? deletionPolicy = null)
    {
        var selectedForeground = foreground ?? new FakeForeground();
        var selectedText = text ?? new FakeTextStrategy();
        var actions = new FakeFixedActions();
        var clock = new FakeClock { UtcNow = Now };
        var safeTarget = new SafeTestTargetRegistry();
        var service = new FocusedInputService(
            selectedForeground,
            selectedText,
            selectedText,
            actions,
            clock,
            new FocusedInputPolicy(options),
            safeTarget,
            deletionPolicy ?? new AllowDeletionPolicy(),
            new BridgeStateStore(),
            new MemoryBridgeLogger());
        return new TestContext(service, selectedForeground, selectedText, actions, clock, safeTarget);
    }

    private sealed record TestContext(
        FocusedInputService Service,
        FakeForeground Foreground,
        FakeTextStrategy Text,
        FakeFixedActions Actions,
        FakeClock Clock,
        SafeTestTargetRegistry SafeTarget);

    private sealed class FakeClock : IClock { public DateTimeOffset UtcNow { get; set; } }
    private sealed class FakeForeground : IForegroundWindowService
    {
        public ForegroundWindow? Current { get; set; } = new(42, 7, "TestEditor", "Test", 77);
        public ForegroundWindow? GetForegroundWindow() => Current;
    }
    private sealed class FakeTextStrategy(Action? after = null) : ITextInjectionStrategy
    {
        public string Name => "Fake";
        public List<string> Values { get; } = [];
        public InjectionResult InsertText(string text) { Values.Add(text); after?.Invoke(); return InjectionResult.Applied; }
    }
    private sealed class FakeFixedActions : IFixedInputActionService
    {
        public List<string> Calls { get; } = [];
        public int EnterCount => Calls.Count(call => call == "Enter");
        public int BackspaceCount { get; private set; }
        public int PasteCount => Calls.Count(call => call == "Paste");
        public InjectionResult PressEnterOnce() { Calls.Add("Enter"); return InjectionResult.Applied; }
        public InjectionResult PressBackspace(int count) { Calls.Add("Backspace"); BackspaceCount += count; return InjectionResult.Applied; }
        public InjectionResult PasteOnce() { Calls.Add("Paste"); return InjectionResult.Applied; }
    }
    private sealed class AllowDeletionPolicy : IDeletionCompatibilityPolicy { public bool CanDelete(ForegroundWindow target, bool safeTestMode) => true; }
    private sealed class FakeClipboard : IClipboardService
    {
        public InjectionResult Result { get; set; } = InjectionResult.Applied;
        public int Attempts { get; private set; }
        public InjectionResult PasteWithTemporaryText(string text, Func<InjectionResult> pasteAction) { Attempts++; return Result.Success ? pasteAction() : Result; }
    }
}
