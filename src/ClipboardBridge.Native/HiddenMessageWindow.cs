using System;
using System.Windows.Forms;

namespace ClipboardBridge.Native
{
    /// <summary>隐藏窗口的消息处理器；m 以引用传入，可设置 Result。</summary>
    internal delegate void HiddenWindowMessageHandler(ref Message m);

    /// <summary>
    /// 只用于接收窗口消息的隐藏窗口（HWND_MESSAGE，message-only）。
    /// 不显示、不进任务栏、不参与 Alt+Tab，也不会激活或抢占焦点。
    /// 必须在拥有消息循环的线程上创建和销毁。
    /// </summary>
    internal sealed class HiddenMessageWindow : NativeWindow, IDisposable
    {
        private static readonly IntPtr HwndMessage = new IntPtr(-3);

        private HiddenWindowMessageHandler _handler;
        private bool _disposed;

        internal HiddenMessageWindow(HiddenWindowMessageHandler handler)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));

            var createParams = new CreateParams
            {
                Parent = HwndMessage,
                Style = 0,
                ExStyle = 0,
                ClassStyle = 0
            };
            CreateHandle(createParams);
        }

        protected override void WndProc(ref Message m)
        {
            // 先让 NativeWindow/DefWindowProc 处理（含窗口创建/销毁等），再交给业务处理器。
            base.WndProc(ref m);
            HiddenWindowMessageHandler handler = _handler;
            if (handler != null)
            {
                handler(ref m);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _handler = null;
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }
}
