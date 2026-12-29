using System;
using System.Runtime.InteropServices;

namespace ClipboardBridge.Native
{
    /// <summary>修饰键状态查询、前台窗口获取与 Ctrl+V 注入。</summary>
    public static class InputSimulator
    {
        private const uint InputKeyboard = 1;
        private const uint KeyEventFKeyUp = 0x0002;
        private const ushort VkControl = 0x11;
        private const ushort VkV = 0x56;
        private const ushort KeyPressedMask = 0x8000;

        // 使用左右键的虚拟键码逐个查询，确保 Ctrl/Alt/Shift/Win 的任一物理键被按住都能识别。
        private static readonly int[] ModifierVirtualKeys =
        {
            0xA0, // VK_LSHIFT
            0xA1, // VK_RSHIFT
            0xA2, // VK_LCONTROL
            0xA3, // VK_RCONTROL
            0xA4, // VK_LMENU
            0xA5, // VK_RMENU
            0x5B, // VK_LWIN
            0x5C  // VK_RWIN
        };

        /// <summary>
        /// Win32 INPUT。x64 下大小 40 字节（Type 4 + 4 字节对齐填充 + union 32），
        /// x86 下 28 字节；联合体布局与平台指针宽度一致。
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct Input
        {
            public uint Type;
            public InputUnion Union;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct InputUnion
        {
            [FieldOffset(0)]
            public MouseInput Mouse;

            [FieldOffset(0)]
            public KeyboardInput Keyboard;

            [FieldOffset(0)]
            public HardwareInput Hardware;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MouseInput
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KeyboardInput
        {
            public ushort VirtualKey;
            public ushort ScanCode;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct HardwareInput
        {
            public uint Msg;
            public ushort ParamL;
            public ushort ParamH;
        }

        /// <summary>Ctrl/Alt/Shift/Win 任一物理键当前是否被按住（GetAsyncKeyState）。</summary>
        public static bool AreModifiersDown()
        {
            for (int i = 0; i < ModifierVirtualKeys.Length; i++)
            {
                short state = NativeInput.GetAsyncKeyState(ModifierVirtualKeys[i]);
                if (((ushort)state & KeyPressedMask) != 0)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>当前前台窗口句柄；没有前台窗口时返回 IntPtr.Zero。</summary>
        public static IntPtr GetForegroundWindow()
        {
            return NativeInput.GetForegroundWindow();
        }

        /// <summary>
        /// 通过 SendInput 注入 Ctrl 按下、V 按下、V 抬起、Ctrl 抬起。
        /// 只有四个事件全部成功写入输入流才返回 true。
        /// </summary>
        public static bool SendCtrlV()
        {
            var inputs = new Input[4];
            inputs[0] = CreateKeyInput(VkControl, 0);
            inputs[1] = CreateKeyInput(VkV, 0);
            inputs[2] = CreateKeyInput(VkV, KeyEventFKeyUp);
            inputs[3] = CreateKeyInput(VkControl, KeyEventFKeyUp);

            uint sent = NativeInput.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Input)));
            return sent == inputs.Length;
        }

        private static Input CreateKeyInput(ushort virtualKey, uint flags)
        {
            return new Input
            {
                Type = InputKeyboard,
                Union = new InputUnion
                {
                    Keyboard = new KeyboardInput
                    {
                        VirtualKey = virtualKey,
                        ScanCode = 0,
                        Flags = flags,
                        Time = 0,
                        ExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        private static class NativeInput
        {
            [DllImport("user32.dll", SetLastError = true)]
            internal static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

            [DllImport("user32.dll")]
            internal static extern short GetAsyncKeyState(int vKey);

            [DllImport("user32.dll")]
            internal static extern IntPtr GetForegroundWindow();
        }
    }
}
