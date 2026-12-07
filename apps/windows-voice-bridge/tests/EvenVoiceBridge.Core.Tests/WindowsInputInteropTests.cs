using EvenVoiceBridge.Windows;
using System.Runtime.InteropServices;

namespace EvenVoiceBridge.Core.Tests;

public sealed class WindowsInputInteropTests
{
    [Fact]
    public void Native_input_layout_matches_the_Windows_INPUT_contract()
    {
        // Regression for the real safe-test text.final failure: declaring only
        // KEYBDINPUT made INPUT 32 bytes on x64, so SendInput returned zero.
        Assert.Equal(NativeMethods.ExpectedInputStructureSize, NativeMethods.InputStructureSize);
        Assert.Equal(Environment.Is64BitProcess ? 40 : 28, NativeMethods.InputStructureSize);
        Assert.Equal(Environment.Is64BitProcess ? 32 : 20, Marshal.SizeOf<BrokenKeyboardOnlyInput>());
    }

    [Fact]
    public void SendInput_failure_exposes_a_safe_reason_without_user_text()
    {
        var message = BridgeWebSocketServer.SafeErrorMessageForTest("INTERNAL_ERROR", InputErrorReasons.SendInputRejected);

        Assert.Contains("Windows rejected", message, StringComparison.Ordinal);
        Assert.DoesNotContain("simulated final text", message, StringComparison.Ordinal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BrokenKeyboardOnlyInput
    {
        public uint Type;
        public BrokenKeyboardOnlyUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct BrokenKeyboardOnlyUnion
    {
        [FieldOffset(0)] public BrokenKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BrokenKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
