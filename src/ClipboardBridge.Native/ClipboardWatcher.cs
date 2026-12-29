using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClipboardBridge.Native
{
    /// <summary>
    /// 通过 AddClipboardFormatListener 监听系统剪贴板变化。
    /// 事件在创建它的线程（拥有消息循环的线程）上触发。
    /// </summary>
    public sealed class ClipboardWatcher : IDisposable
    {
        private HiddenMessageWindow _window;
        private bool _disposed;

        /// <summary>收到 WM_CLIPBOARDUPDATE 时在消息循环线程触发。</summary>
        public event EventHandler ClipboardChanged;

        public ClipboardWatcher()
        {
            HiddenMessageWindow window = new HiddenMessageWindow(OnWindowMessage);
            _window = window;

            if (!NativeMethods.AddClipboardFormatListener(window.Handle))
            {
                int error = Marshal.GetLastWin32Error();
                _disposed = true;
                _window = null;
                window.Dispose();
                throw new Win32Exception(error, "无法注册剪贴板监听（AddClipboardFormatListener 失败）。");
            }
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

        /// <summary>移除监听并销毁隐藏窗口。可重复调用。</summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            HiddenMessageWindow window = _window;
            _window = null;
            ClipboardChanged = null;

            if (window != null)
            {
                try
                {
                    if (window.Handle != IntPtr.Zero)
                    {
                        NativeMethods.RemoveClipboardFormatListener(window.Handle);
                    }
                }
                finally
                {
                    window.Dispose();
                }
            }
        }

        private void OnWindowMessage(ref Message m)
        {
            if (_disposed || m.Msg != NativeMethods.WM_CLIPBOARDUPDATE)
            {
                return;
            }

            m.Result = IntPtr.Zero;
            EventHandler handler = ClipboardChanged;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }
    }
}
