using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EvenVoiceBridge.Core;

namespace EvenVoiceBridge.Windows;

internal sealed class Win32ForegroundWindowService : IForegroundWindowService
{
    public ForegroundWindow? GetForegroundWindow()
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == 0) return null;
        var threadId = NativeMethods.GetWindowThreadProcessId(window, out var processId);
        if (processId == 0) return null;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            var info = new NativeMethods.GuiThreadInfo { Size = Marshal.SizeOf<NativeMethods.GuiThreadInfo>() };
            var focusedControl = NativeMethods.GetGUIThreadInfo(threadId, ref info) ? info.Focus : 0;
            return new ForegroundWindow(window, (int)processId, process.ProcessName, process.MainWindowTitle, focusedControl);
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

internal sealed class SendInputService : ITextInjectionStrategy, IFixedInputActionService
{
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;
    private const ushort VirtualKeyBack = 0x08;
    private const ushort VirtualKeyReturn = 0x0D;
    private const ushort VirtualKeyControl = 0x11;
    private const ushort VirtualKeyV = 0x56;
    private const int BatchInputs = 256;

    public string Name => "KEYEVENTF_UNICODE";

    public InjectionResult InsertText(string text)
    {
        foreach (var batch in text.Chunk(BatchInputs / 2))
        {
            var inputs = new NativeMethods.Input[batch.Length * 2];
            for (var index = 0; index < batch.Length; index++)
            {
                inputs[index * 2] = KeyboardInput(0, batch[index], KeyEventUnicode);
                inputs[index * 2 + 1] = KeyboardInput(0, batch[index], KeyEventUnicode | KeyEventKeyUp);
            }
            var result = Send(inputs);
            if (!result.Success) return result;
        }
        return InjectionResult.Applied;
    }

    public InjectionResult PressEnterOnce() => Send([
        KeyboardInput(VirtualKeyReturn, '\0', 0),
        KeyboardInput(VirtualKeyReturn, '\0', KeyEventKeyUp)
    ]);

    public InjectionResult PressBackspace(int graphemeClusterCount)
    {
        if (graphemeClusterCount < 1) return InjectionResult.Failed("UNSAFE_ACTION");
        var remaining = graphemeClusterCount;
        while (remaining > 0)
        {
            var keyCount = Math.Min(remaining, BatchInputs / 2);
            var inputs = new NativeMethods.Input[keyCount * 2];
            for (var index = 0; index < keyCount; index++)
            {
                inputs[index * 2] = KeyboardInput(VirtualKeyBack, '\0', 0);
                inputs[index * 2 + 1] = KeyboardInput(VirtualKeyBack, '\0', KeyEventKeyUp);
            }
            var result = Send(inputs);
            if (!result.Success) return result;
            remaining -= keyCount;
        }
        return InjectionResult.Applied;
    }

    public InjectionResult PasteOnce() => Send([
        KeyboardInput(VirtualKeyControl, '\0', 0),
        KeyboardInput(VirtualKeyV, '\0', 0),
        KeyboardInput(VirtualKeyV, '\0', KeyEventKeyUp),
        KeyboardInput(VirtualKeyControl, '\0', KeyEventKeyUp)
    ]);

    private static NativeMethods.Input KeyboardInput(ushort virtualKey, char unicode, uint flags) => new()
    {
        Type = 1,
        Union = new NativeMethods.InputUnion
        {
            Keyboard = new NativeMethods.KeyboardInput
            {
                VirtualKey = virtualKey,
                ScanCode = unicode,
                Flags = flags
            }
        }
    };

    private static InjectionResult Send(NativeMethods.Input[] inputs)
    {
        if (inputs.Length == 0) return InjectionResult.Applied;
        var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.Input>());
        return sent == inputs.Length
            ? InjectionResult.Applied
            : InjectionResult.Failed("INTERNAL_ERROR", InputErrorReasons.SendInputRejected);
    }
}

internal sealed class StaClipboardService : IClipboardService, IDisposable
{
    private const int RetryCount = 5;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan PasteReadDelay = TimeSpan.FromMilliseconds(180);
    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _thread;

    public StaClipboardService()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "EvenVoiceBridge.ClipboardSTA" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public InjectionResult PasteWithTemporaryText(string text, Func<InjectionResult> pasteAction)
    {
        var completion = new TaskCompletionSource<InjectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _work.Add(() => completion.TrySetResult(PasteOnSta(text, pasteAction)));
        }
        catch (InvalidOperationException)
        {
            return InjectionResult.Failed("INTERNAL_ERROR");
        }
        return completion.Task.Wait(TimeSpan.FromSeconds(3)) ? completion.Task.Result : InjectionResult.Failed("INTERNAL_ERROR");
    }

    private static InjectionResult PasteOnSta(string text, Func<InjectionResult> pasteAction)
    {
        DataObject? snapshot = null;
        var snapshotCaptured = false;
        try
        {
            if (!TrySnapshotClipboard(out snapshot)) return InjectionResult.Failed("INTERNAL_ERROR");
            snapshotCaptured = true;
            if (!TryClipboard(() => Clipboard.SetText(text, TextDataFormat.UnicodeText))) return InjectionResult.Failed("INTERNAL_ERROR");
            var pasted = pasteAction();
            if (!pasted.Success) return pasted;
            Thread.Sleep(PasteReadDelay);
            return InjectionResult.Applied;
        }
        catch (ExternalException)
        {
            return InjectionResult.Failed("INTERNAL_ERROR");
        }
        finally
        {
            if (snapshotCaptured)
            {
                if (snapshot is not null) TryClipboard(() => Clipboard.SetDataObject(snapshot, true));
                else TryClipboard(Clipboard.Clear);
            }
        }
    }

    private static bool TrySnapshotClipboard(out DataObject? snapshot)
    {
        snapshot = null;
        IDataObject? source = null;
        if (!TryClipboard(() => source = Clipboard.GetDataObject())) return false;
        if (source is null) return true;
        var copy = new DataObject();
        foreach (var format in source.GetFormats(autoConvert: false))
        {
            try
            {
                var value = source.GetData(format, autoConvert: false);
                if (value is not null) copy.SetData(format, autoConvert: false, value);
            }
            catch (ExternalException) { }
        }
        snapshot = copy.GetFormats(autoConvert: false).Length == 0 ? null : copy;
        return true;
    }

    private static bool TryClipboard(Action action)
        => BoundedClipboardRetry.TryExecute(action, RetryCount, () => Thread.Sleep(RetryDelay));

    private void Run()
    {
        foreach (var action in _work.GetConsumingEnumerable()) action();
    }

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(2));
        _work.Dispose();
    }
}

internal static class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        // INPUT is a native union. MOUSEINPUT is larger than KEYBDINPUT on x64,
        // so it must be represented even though this application only sends keys.
        // Omitting it shrinks INPUT to 32 bytes instead of the required 40 bytes
        // and causes SendInput to reject every request.
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HardwareInput
    {
        public uint Message;
        public ushort ParameterLow;
        public ushort ParameterHigh;
    }

    internal static int InputStructureSize => Marshal.SizeOf<Input>();

    internal static int ExpectedInputStructureSize => IntPtr.Size == 8 ? 40 : 28;

    [StructLayout(LayoutKind.Sequential)]
    internal struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public nint Active;
        public nint Focus;
        public nint Capture;
        public nint MenuOwner;
        public nint MoveSize;
        public nint Caret;
        public System.Drawing.Rectangle CaretRect;
    }

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterHotKey(nint window, int id);
}
