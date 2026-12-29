using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClipboardBridge.Native
{
    /// <summary>
    /// 基于 RegisterHotKey 的全局热键管理器。必须在拥有消息循环的线程上创建。
    /// 注册使用 MOD_NOREPEAT；WM_HOTKEY 在创建它的线程上以 HotkeyPressed 事件抛出。
    /// </summary>
    public sealed class HotkeyManager : IDisposable
    {
        private const int ErrorInvalidParameter = 87;
        private const int ErrorInvalidWindowHandle = 1400;

        private readonly Dictionary<int, HotkeyGesture> _registered = new Dictionary<int, HotkeyGesture>();
        private HiddenMessageWindow _window;
        private bool _disposed;

        public event EventHandler<HotkeyPressedEventArgs> HotkeyPressed;

        /// <summary>最近一次失败调用的 Win32 错误码；成功调用后为 0。</summary>
        public int LastError { get; private set; }

        public HotkeyManager()
        {
            _window = new HiddenMessageWindow(OnWindowMessage);
        }

        /// <summary>隐藏消息窗口的句柄（供测试验证消息接线；释放后为 IntPtr.Zero）。</summary>
        internal IntPtr WindowHandle
        {
            get
            {
                HiddenMessageWindow window = _window;
                return window != null ? window.Handle : IntPtr.Zero;
            }
        }

        /// <summary>
        /// 注册热键。同一 id 再次注册会先释放旧组合再注册新组合（替换）。
        /// 失败返回 false 而不抛出，并把 Win32 错误码写入 LastError。
        /// </summary>
        public bool TryRegister(int id, HotkeyGesture gesture)
        {
            if (gesture == null)
            {
                throw new ArgumentNullException(nameof(gesture));
            }

            HiddenMessageWindow window = _window;
            if (_disposed || window == null || window.Handle == IntPtr.Zero)
            {
                LastError = ErrorInvalidWindowHandle;
                return false;
            }

            Keys key = gesture.Key & Keys.KeyCode;
            // 安全网：无修饰键（如直接构造的裸键）或无按键的组合不允许进入系统热键表。
            if (gesture.Modifiers == HotkeyModifiers.None || key == Keys.None)
            {
                LastError = ErrorInvalidParameter;
                return false;
            }

            // 同一个 id 再次注册时先释放旧组合，实现“替换”语义。
            if (_registered.ContainsKey(id))
            {
                Unregister(id);
                if (_disposed || _window == null)
                {
                    LastError = ErrorInvalidWindowHandle;
                    return false;
                }
                window = _window;
            }

            uint modifiers = (uint)gesture.Modifiers
                & (NativeMethods.MOD_ALT | NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT | NativeMethods.MOD_WIN);
            modifiers |= NativeMethods.MOD_NOREPEAT;

            if (!NativeMethods.RegisterHotKey(window.Handle, id, modifiers, (uint)key))
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }

            _registered[id] = gesture;
            LastError = 0;
            return true;
        }

        /// <summary>注销指定 id 的热键；未注册的 id 直接忽略。</summary>
        public void Unregister(int id)
        {
            if (!_registered.Remove(id))
            {
                return;
            }

            HiddenMessageWindow window = _window;
            if (window == null || window.Handle == IntPtr.Zero)
            {
                LastError = ErrorInvalidWindowHandle;
                return;
            }

            if (!NativeMethods.UnregisterHotKey(window.Handle, id))
            {
                LastError = Marshal.GetLastWin32Error();
                return;
            }
            LastError = 0;
        }

        /// <summary>注销本管理器注册的全部热键。</summary>
        public void UnregisterAll()
        {
            if (_disposed)
            {
                return;
            }

            var ids = new List<int>(_registered.Keys);
            for (int i = 0; i < ids.Count; i++)
            {
                Unregister(ids[i]);
            }
        }

        /// <summary>注销全部热键并销毁隐藏窗口。可重复调用。</summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            HotkeyPressed = null;

            HiddenMessageWindow window = _window;
            _window = null;
            var ids = new List<int>(_registered.Keys);
            _registered.Clear();

            if (window != null)
            {
                if (window.Handle != IntPtr.Zero)
                {
                    for (int i = 0; i < ids.Count; i++)
                    {
                        NativeMethods.UnregisterHotKey(window.Handle, ids[i]);
                    }
                }
                window.Dispose();
            }
        }

        private void OnWindowMessage(ref Message m)
        {
            if (_disposed || m.Msg != NativeMethods.WM_HOTKEY)
            {
                return;
            }

            m.Result = IntPtr.Zero;
            EventHandler<HotkeyPressedEventArgs> handler = HotkeyPressed;
            if (handler != null)
            {
                handler(this, new HotkeyPressedEventArgs(m.WParam.ToInt32()));
            }
        }
    }
}
