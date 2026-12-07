using System.Runtime.ExceptionServices;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using EvenVoiceBridge.Core;
using EvenVoiceBridge.Windows;
using System.Windows.Forms;

namespace EvenVoiceBridge.Core.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WindowsSafeTextFinalIntegrationCollection
{
    public const string Name = "Windows foreground input integration";
}

[Collection(WindowsSafeTextFinalIntegrationCollection.Name)]
public sealed class WindowsSafeTextFinalIntegrationTests
{
    private const string Token = "test-only-token-1234567890123456";

    [Fact]
    public void Authenticated_text_final_is_inserted_into_only_the_registered_test_box_and_never_enters()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new Form
                {
                    Text = "Even Voice Bridge regression target",
                    Width = 420,
                    Height = 180,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.CenterScreen
                };
                using var testBox = new TextBox
                {
                    Multiline = true,
                    AcceptsReturn = true,
                    Dock = DockStyle.Fill
                };
                form.Controls.Add(testBox);
                form.Show();
                FocusTestBox(form, testBox);

                var foreground = new Win32ForegroundWindowService();
                var observed = foreground.GetForegroundWindow();
                Assert.NotNull(observed);
                Assert.Equal(form.Handle, observed.Handle);
                Assert.Equal(testBox.Handle, observed.FocusedControlHandle);

                var safeTarget = new SafeTestTargetRegistry();
                safeTarget.Set(testBox.Handle);
                var sendInput = new SendInputService();
                var state = new BridgeStateStore();
                using var logger = new MemoryBridgeLogger();
                var input = new FocusedInputService(
                    foreground,
                    sendInput,
                    sendInput,
                    sendInput,
                    new SystemClock(),
                    new FocusedInputPolicy(new FocusedInputOptions(SafeTestMode: true)),
                    safeTarget,
                    new VerifiedDeletionCompatibilityPolicy(),
                    state,
                    logger);
                var processor = new ProtocolV1Processor(Token, new PairingCodeService(), state, logger, focusedInput: input);
                var connection = new ProtocolConnectionContext();
                var sessionId = Guid.NewGuid();

                var authResult = processor.Process(Message(sessionId, 1, "auth", new { method = "paired-token", token = Token }), connection);
                Assert.Equal("ack", Assert.Single(authResult.Responses).Type);

                var stoppedResult = processor.Process(Message(sessionId, 2, "recording.stopped", new
                {
                    utteranceId = Guid.NewGuid(),
                    stoppedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                    reason = "released"
                }), connection);
                Assert.Equal("ack", Assert.Single(stoppedResult.Responses).Type);
                Application.DoEvents();
                Assert.Empty(testBox.Text);

                var finalMessage = Message(sessionId, 3, "text.final", new
                {
                    utteranceId = Guid.NewGuid(),
                    text = "这是回归测试",
                    language = "zh-CN"
                });
                var finalResult = processor.Process(finalMessage, connection);

                Assert.Null(finalResult.ErrorCode);
                var ack = Assert.Single(finalResult.Responses);
                Assert.Equal("ack", ack.Type);
                Assert.Equal("text_inserted", ack.Effect);

                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (testBox.Text.Length == 0 && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }

                Assert.Equal("这是回归测试", testBox.Text);
                Assert.DoesNotContain("\r", testBox.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("\n", testBox.Text, StringComparison.Ordinal);
                Assert.Equal(BridgeStatus.Inserted, state.Current.Status);
                Assert.DoesNotContain("这是回归测试", logger.Joined, StringComparison.Ordinal);

                var replayResult = processor.Process(finalMessage, connection);
                Assert.Equal("ignored_duplicate", Assert.Single(replayResult.Responses).Status);
                Application.DoEvents();
                Assert.Equal("这是回归测试", testBox.Text);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "EvenVoiceBridge.SafeTextFinalRegression"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "The WinForms safe-target regression test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void V1_click_toggle_then_fake_final_crosses_real_WebSocket_without_Enter_or_duplicate_insertion()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            BridgeWebSocketServer? server = null;
            try
            {
                using var form = new Form
                {
                    Text = "Even Voice Bridge WebSocket regression target",
                    Width = 420,
                    Height = 180,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.CenterScreen
                };
                using var testBox = new TextBox { Multiline = true, AcceptsReturn = true, Dock = DockStyle.Fill };
                form.Controls.Add(testBox);
                form.Show();
                FocusTestBox(form, testBox);

                var safeTarget = new SafeTestTargetRegistry();
                safeTarget.Set(testBox.Handle);
                var sendInput = new SendInputService();
                var fixedActions = new CountingFixedActions(sendInput);
                var state = new BridgeStateStore();
                using var logger = new MemoryBridgeLogger();
                var input = new FocusedInputService(
                    new Win32ForegroundWindowService(),
                    sendInput,
                    sendInput,
                    fixedActions,
                    new SystemClock(),
                    new FocusedInputPolicy(new FocusedInputOptions(SafeTestMode: true)),
                    safeTarget,
                    new VerifiedDeletionCompatibilityPolicy(),
                    state,
                    logger);
                var processor = new ProtocolV1Processor(Token, new PairingCodeService(), state, logger, focusedInput: input);
                var port = FreePort();
                server = new BridgeWebSocketServer(processor, state, logger, new BridgeServerOptions(
                    Port: port,
                    ListenAddresses: [IPAddress.Loopback],
                    HeartbeatInterval: TimeSpan.FromMinutes(1)));
                server.StartAsync().GetAwaiter().GetResult();

                using var client = new ClientWebSocket();
                client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/voice-bridge/v1"), CancellationToken.None).GetAwaiter().GetResult();
                var sessionId = Guid.NewGuid();
                var utteranceId = Guid.NewGuid();
                AssertAck(client, Message(sessionId, 1, "auth", new { method = "paired-token", token = Token }));
                AssertAck(client, Message(sessionId, 2, "recording.started", new
                {
                    utteranceId,
                    startedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O")
                }));

                Thread.Sleep(450);
                AssertAck(client, Message(sessionId, 3, "recording.stopped", new
                {
                    utteranceId,
                    stoppedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
                    reason = "user_stopped"
                }));
                Application.DoEvents();
                Assert.Empty(testBox.Text);
                Assert.Equal(0, fixedActions.EnterCount);

                var finalMessageId = Guid.NewGuid();
                FocusTestBox(form, testBox);
                var finalMessage = Message(sessionId, 4, "text.final", new
                {
                    utteranceId,
                    text = "这是 Even G2 测试文字",
                    language = "zh-CN"
                }, finalMessageId);
                var firstFinalAck = AssertAck(client, finalMessage);
                Assert.Equal("text_inserted", firstFinalAck.RootElement.GetProperty("payload").GetProperty("effect").GetString());
                Application.DoEvents();
                Assert.Equal("这是 Even G2 测试文字", testBox.Text);
                Assert.Equal(0, fixedActions.EnterCount);

                var replayAck = AssertAck(client, finalMessage);
                Assert.Equal("ignored_duplicate", replayAck.RootElement.GetProperty("payload").GetProperty("status").GetString());
                Application.DoEvents();
                Assert.Equal("这是 Even G2 测试文字", testBox.Text);
                Assert.Equal(0, fixedActions.EnterCount);
                Assert.DoesNotContain("这是 Even G2 测试文字", logger.Joined, StringComparison.Ordinal);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                if (server is not null) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "EvenVoiceBridge.Step05WebSocketRegression"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(completed.Wait(TimeSpan.FromSeconds(15)), "The STEP 05 WebSocket regression test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void Actual_TypeScript_phone_client_and_gesture_arbiter_complete_safe_STEP05_E2E()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            BridgeWebSocketServer? server = null;
            Process? phoneClient = null;
            try
            {
                using var form = new Form
                {
                    Text = "Even Voice Bridge TypeScript E2E target",
                    Width = 420,
                    Height = 180,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.CenterScreen
                };
                using var testBox = new TextBox { Multiline = true, AcceptsReturn = true, Dock = DockStyle.Fill };
                form.Controls.Add(testBox);
                form.Show();
                FocusTestBox(form, testBox);

                var safeTarget = new SafeTestTargetRegistry();
                safeTarget.Set(testBox.Handle);
                var sendInput = new SendInputService();
                var fixedActions = new CountingFixedActions(sendInput);
                var state = new BridgeStateStore();
                using var logger = new MemoryBridgeLogger();
                var input = new FocusedInputService(
                    new Win32ForegroundWindowService(),
                    sendInput,
                    sendInput,
                    fixedActions,
                    new SystemClock(),
                    new FocusedInputPolicy(new FocusedInputOptions(SafeTestMode: true)),
                    safeTarget,
                    new VerifiedDeletionCompatibilityPolicy(),
                    state,
                    logger);
                var processor = new ProtocolV1Processor(Token, new PairingCodeService(), state, logger, focusedInput: input);
                var port = FreePort();
                server = new BridgeWebSocketServer(processor, state, logger, new BridgeServerOptions(
                    Port: port,
                    ListenAddresses: [IPAddress.Loopback],
                    HeartbeatInterval: TimeSpan.FromMinutes(1)));
                server.StartAsync().GetAwaiter().GetResult();

                var repository = FindRepositoryRoot();
                var plugin = Path.Combine(repository, "apps", "even-hub-plugin");
                var tsx = Path.Combine(plugin, "node_modules", "tsx", "dist", "cli.mjs");
                var script = Path.Combine(plugin, "test", "windows-live-e2e-client.ts");
                var start = new ProcessStartInfo("node")
                {
                    WorkingDirectory = plugin,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add(tsx);
                start.ArgumentList.Add(script);
                start.ArgumentList.Add($"ws://127.0.0.1:{port}/voice-bridge/v1");
                start.Environment["EVB_E2E_TOKEN"] = Token;
                phoneClient = Process.Start(start) ?? throw new InvalidOperationException("Could not start the TypeScript phone client.");

                Assert.Equal("TOGGLE_STOPPED_ACK_NO_ENTER", ReadMarker(phoneClient));
                Application.DoEvents();
                Assert.Empty(testBox.Text);
                Assert.Equal(0, fixedActions.EnterCount);

                FocusTestBox(form, testBox);
                phoneClient.StandardInput.WriteLine("continue");
                Assert.Equal("FINAL_ACK_ONCE_NO_ENTER", ReadMarker(phoneClient));
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (testBox.Text.Length == 0 && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Assert.Equal("这是 Even G2 测试文字", testBox.Text);
                Assert.Equal(0, fixedActions.EnterCount);
                Assert.True(phoneClient.WaitForExit(5_000), "The TypeScript phone client did not exit.");
                Assert.Equal(0, phoneClient.ExitCode);
                Assert.DoesNotContain("这是 Even G2 测试文字", logger.Joined, StringComparison.Ordinal);
            }
            catch (Exception exception)
            {
                var stderr = phoneClient?.HasExited == true ? phoneClient.StandardError.ReadToEnd() : string.Empty;
                failure = string.IsNullOrWhiteSpace(stderr)
                    ? exception
                    : new InvalidOperationException($"{exception.Message} TypeScript stderr: {stderr}", exception);
            }
            finally
            {
                if (phoneClient is { HasExited: false }) phoneClient.Kill(entireProcessTree: true);
                phoneClient?.Dispose();
                if (server is not null) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "EvenVoiceBridge.TypeScriptStep05E2E"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(completed.Wait(TimeSpan.FromSeconds(25)), "The cross-language STEP 05 E2E test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static string Message(Guid sessionId, long sequence, string type, object payload, Guid? messageId = null) => JsonSerializer.Serialize(new
    {
        protocolVersion = 1,
        messageId = messageId ?? Guid.NewGuid(),
        sessionId,
        sequence,
        sentAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O"),
        type,
        payload
    });

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void FocusTestBox(Form form, TextBox testBox)
    {
        var previousForeground = NativeMethods.GetForegroundWindow();
        var foregroundThread = previousForeground == 0
            ? 0
            : NativeMethods.GetWindowThreadProcessId(previousForeground, out _);
        var currentThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != currentThread &&
            AttachThreadInput(currentThread, foregroundThread, true);
        form.Activate();
        NativeMethods.SetForegroundWindow(form.Handle);
        testBox.Select();
        testBox.Focus();
        if (attached) AttachThreadInput(currentThread, foregroundThread, false);
        var foreground = new Win32ForegroundWindowService();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            var observed = foreground.GetForegroundWindow();
            if (observed?.Handle == form.Handle && observed.FocusedControlHandle == testBox.Handle) return;
            NativeMethods.SetForegroundWindow(form.Handle);
            testBox.Select();
            testBox.Focus();
            Thread.Sleep(10);
        }
        var actual = foreground.GetForegroundWindow();
        Assert.Equal(form.Handle, actual?.Handle ?? 0);
        Assert.Equal(testBox.Handle, actual?.FocusedControlHandle ?? 0);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint attachThreadId, uint attachToThreadId, bool attach);

    private static JsonDocument AssertAck(ClientWebSocket client, string message)
    {
        client.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
        var buffer = new byte[65_536];
        var received = client.ReceiveAsync(buffer, CancellationToken.None).GetAwaiter().GetResult();
        var response = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
        Assert.Equal("ack", response.RootElement.GetProperty("type").GetString());
        return response;
    }

    private static string ReadMarker(Process process) =>
        process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult() ??
        throw new InvalidOperationException("The TypeScript phone client exited without a marker.");

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "apps", "even-hub-plugin", "package.json"))) return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate the repository root for the TypeScript E2E client.");
    }

    private sealed class CountingFixedActions(IFixedInputActionService inner) : IFixedInputActionService
    {
        public int EnterCount { get; private set; }
        public InjectionResult PressEnterOnce()
        {
            EnterCount++;
            return inner.PressEnterOnce();
        }
        public InjectionResult PressBackspace(int graphemeClusterCount) => inner.PressBackspace(graphemeClusterCount);
        public InjectionResult PasteOnce() => inner.PasteOnce();
    }
}
