using System;
using System.Runtime.InteropServices;
using ClipboardBridge.Native;

namespace ClipboardBridge.Native.Tests
{
    internal static class InputSimulatorTests
    {
        public static void InputStructureLayoutMatchesPlatform()
        {
            bool x64 = IntPtr.Size == 8;

            // Win32 INPUT：x64 为 40 字节（type 4 + 4 填充 + union 32），x86 为 28 字节。
            Assert.Equal(x64 ? 40 : 28, Marshal.SizeOf(typeof(InputSimulator.Input)), "INPUT 结构大小");
            Assert.Equal(x64 ? 8 : 4, (int)Marshal.OffsetOf(typeof(InputSimulator.Input), nameof(InputSimulator.Input.Union)),
                "INPUT.union 的偏移");
            Assert.Equal(0, (int)Marshal.OffsetOf(typeof(InputSimulator.Input), nameof(InputSimulator.Input.Type)),
                "INPUT.type 的偏移");

            // union 各成员在偏移 0 重叠，大小由 MOUSEINPUT 决定。
            Assert.Equal(x64 ? 32 : 24, Marshal.SizeOf(typeof(InputSimulator.MouseInput)), "MOUSEINPUT 结构大小");
            Assert.Equal(x64 ? 24 : 16, Marshal.SizeOf(typeof(InputSimulator.KeyboardInput)), "KEYBDINPUT 结构大小");
            Assert.Equal(8, Marshal.SizeOf(typeof(InputSimulator.HardwareInput)), "HARDWAREINPUT 结构大小");

            // KEYBDINPUT：wVk(2) wScan(2) dwFlags(4) time(4) [x64 填充 4] dwExtraInfo(IntPtr)。
            Assert.Equal(0, (int)Marshal.OffsetOf(typeof(InputSimulator.KeyboardInput), nameof(InputSimulator.KeyboardInput.VirtualKey)),
                "KEYBDINPUT.wVk 的偏移");
            Assert.Equal(2, (int)Marshal.OffsetOf(typeof(InputSimulator.KeyboardInput), nameof(InputSimulator.KeyboardInput.ScanCode)),
                "KEYBDINPUT.wScan 的偏移");
            Assert.Equal(4, (int)Marshal.OffsetOf(typeof(InputSimulator.KeyboardInput), nameof(InputSimulator.KeyboardInput.Flags)),
                "KEYBDINPUT.dwFlags 的偏移");
            Assert.Equal(8, (int)Marshal.OffsetOf(typeof(InputSimulator.KeyboardInput), nameof(InputSimulator.KeyboardInput.Time)),
                "KEYBDINPUT.time 的偏移");
            Assert.Equal(x64 ? 16 : 12, (int)Marshal.OffsetOf(typeof(InputSimulator.KeyboardInput), nameof(InputSimulator.KeyboardInput.ExtraInfo)),
                "KEYBDINPUT.dwExtraInfo 的偏移");

            // MOUSEINPUT：dx(4) dy(4) mouseData(4) dwFlags(4) time(4) [x64 填充 4] dwExtraInfo(IntPtr)。
            Assert.Equal(0, (int)Marshal.OffsetOf(typeof(InputSimulator.MouseInput), nameof(InputSimulator.MouseInput.Dx)), "MOUSEINPUT.dx 的偏移");
            Assert.Equal(4, (int)Marshal.OffsetOf(typeof(InputSimulator.MouseInput), nameof(InputSimulator.MouseInput.Dy)), "MOUSEINPUT.dy 的偏移");
            Assert.Equal(8, (int)Marshal.OffsetOf(typeof(InputSimulator.MouseInput), nameof(InputSimulator.MouseInput.MouseData)), "MOUSEINPUT.mouseData 的偏移");
            Assert.Equal(12, (int)Marshal.OffsetOf(typeof(InputSimulator.MouseInput), nameof(InputSimulator.MouseInput.Flags)), "MOUSEINPUT.dwFlags 的偏移");
            Assert.Equal(x64 ? 16 : 12, (int)Marshal.OffsetOf(typeof(InputSimulator.MouseInput), nameof(InputSimulator.MouseInput.Time)), "MOUSEINPUT.time 的偏移");
            Assert.Equal(x64 ? 24 : 20, (int)Marshal.OffsetOf(typeof(InputSimulator.MouseInput), nameof(InputSimulator.MouseInput.ExtraInfo)),
                "MOUSEINPUT.dwExtraInfo 的偏移");

            // HARDWAREINPUT：uMsg(4) wParamL(2) wParamH(2)。
            Assert.Equal(0, (int)Marshal.OffsetOf(typeof(InputSimulator.HardwareInput), nameof(InputSimulator.HardwareInput.Msg)), "HARDWAREINPUT.uMsg 的偏移");
            Assert.Equal(4, (int)Marshal.OffsetOf(typeof(InputSimulator.HardwareInput), nameof(InputSimulator.HardwareInput.ParamL)), "HARDWAREINPUT.wParamL 的偏移");
            Assert.Equal(6, (int)Marshal.OffsetOf(typeof(InputSimulator.HardwareInput), nameof(InputSimulator.HardwareInput.ParamH)), "HARDWAREINPUT.wParamH 的偏移");

            if (!x64)
            {
                Console.WriteLine("       [INFO] 当前测试进程不是 x64（" + (IntPtr.Size * 8) + " 位），仅验证了 x86 布局。");
            }
        }

        public static void BasicCalls()
        {
            // 仅调用，不假设当前没有按住修饰键。
            bool modifiersDown = InputSimulator.AreModifiersDown();
            if (modifiersDown)
            {
                Console.WriteLine("       [INFO] 当前有修饰键被按住（不影响本用例，仅记录）。");
            }

            IntPtr foreground = InputSimulator.GetForegroundWindow();
            Assert.NotEqual(IntPtr.Zero, foreground, "GetForegroundWindow 在桌面会话中应返回非空窗口句柄");

            // 只验证 SendCtrlV 的公共签名存在，不调用：契约禁止单元测试向系统盲发按键（由 QA 做端到端验证）。
            Func<bool> sendCtrlV = InputSimulator.SendCtrlV;
            Assert.NotNull(sendCtrlV, "InputSimulator.SendCtrlV 应存在且签名为 static bool SendCtrlV()");
        }
    }
}
