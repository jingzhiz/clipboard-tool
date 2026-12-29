using System;

namespace ClipboardBridge.Native
{
    /// <summary>全局热键修饰键。数值与 Win32 MOD_* 常量一致。</summary>
    [Flags]
    public enum HotkeyModifiers
    {
        None = 0,
        Alt = 1,
        Control = 2,
        Shift = 4,
        Windows = 8
    }
}
