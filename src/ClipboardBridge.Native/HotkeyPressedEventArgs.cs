using System;

namespace ClipboardBridge.Native
{
    /// <summary>WM_HOTKEY 事件参数。</summary>
    public sealed class HotkeyPressedEventArgs : EventArgs
    {
        public HotkeyPressedEventArgs(int id)
        {
            Id = id;
        }

        /// <summary>RegisterHotKey 时使用的热键 id。</summary>
        public int Id { get; }
    }
}
