using System;
using System.Collections.Specialized;
using System.Drawing;
using System.Windows.Forms;
using ClipboardBridge.Native;

namespace ClipboardBridge.App
{
    /// <summary>
    /// App 层用到的全部剪贴板操作的可注入抽象。
    /// 默认实现 <see cref="WinFormsClipboardPlatform"/> 直接调用 System.Windows.Forms.Clipboard 与
    /// ClipboardSequence.Get()，生产行为不变；测试程序集（InternalsVisibleTo("ClipboardBridge.QA")）
    /// 可注入内存假实现，在锁屏/无交互桌面环境模拟完整收发流程。
    /// 与 WinForms.Clipboard 一样，所有成员都应在 UI 线程（STA）调用。
    /// </summary>
    internal interface IClipboardPlatform
    {
        /// <summary>当前剪贴板序列号（ClipboardSequence.Get）。每次外部复制/我方写入后都会变化。</summary>
        uint GetSequence();

        bool ContainsFileDropList();

        StringCollection GetFileDropList();

        bool ContainsImage();

        /// <summary>返回剪贴板图片的副本（net48 声明为 Image，通常为 Bitmap）。调用方负责释放。</summary>
        Image GetImage();

        IDataObject GetDataObject();

        bool ContainsText();

        bool ContainsText(TextDataFormat format);

        string GetText();

        string GetText(TextDataFormat format);

        /// <summary>写剪贴板（DataObject）。参数语义同 Clipboard.SetDataObject(data, copy, retryTimes, retryDelay)。</summary>
        void SetDataObject(DataObject data, bool copy, int retryTimes, int retryDelay);

        /// <summary>写纯文本（参数语义同 Clipboard.SetText(text, format)）。</summary>
        void SetText(string text, TextDataFormat format);
    }

    /// <summary>IClipboardPlatform 的生产实现：System.Windows.Forms.Clipboard + ClipboardSequence.Get()。</summary>
    internal sealed class WinFormsClipboardPlatform : IClipboardPlatform
    {
        public uint GetSequence()
        {
            return ClipboardSequence.Get();
        }

        public bool ContainsFileDropList()
        {
            return Clipboard.ContainsFileDropList();
        }

        public StringCollection GetFileDropList()
        {
            return Clipboard.GetFileDropList();
        }

        public bool ContainsImage()
        {
            return Clipboard.ContainsImage();
        }

        public Image GetImage()
        {
            return Clipboard.GetImage();
        }

        public IDataObject GetDataObject()
        {
            return Clipboard.GetDataObject();
        }

        public bool ContainsText()
        {
            return Clipboard.ContainsText();
        }

        public bool ContainsText(TextDataFormat format)
        {
            return Clipboard.ContainsText(format);
        }

        public string GetText()
        {
            return Clipboard.GetText();
        }

        public string GetText(TextDataFormat format)
        {
            return Clipboard.GetText(format);
        }

        public void SetDataObject(DataObject data, bool copy, int retryTimes, int retryDelay)
        {
            Clipboard.SetDataObject(data, copy, retryTimes, retryDelay);
        }

        public void SetText(string text, TextDataFormat format)
        {
            Clipboard.SetText(text, format);
        }
    }

    /// <summary>
    /// 模拟输入/前台窗口查询的可注入抽象。默认实现 <see cref="NativeInputPlatform"/> 包装
    /// ClipboardBridge.Native.InputSimulator；测试可注入假实现以模拟“修饰键已松开/前台窗口未变/注入成功”。
    /// </summary>
    internal interface IInputPlatform
    {
        /// <summary>Ctrl/Alt/Shift/Win 是否有任一物理按住（对应 InputSimulator.AreModifiersDown）。</summary>
        bool AreModifiersDown();

        /// <summary>当前前台窗口句柄（对应 InputSimulator.GetForegroundWindow）。</summary>
        IntPtr GetForegroundWindow();

        /// <summary>注入 Ctrl+V；四个 SendInput 事件全部成功才返回 true（对应 InputSimulator.SendCtrlV）。</summary>
        bool SendCtrlV();
    }

    /// <summary>IInputPlatform 的生产实现：包装 ClipboardBridge.Native.InputSimulator。</summary>
    internal sealed class NativeInputPlatform : IInputPlatform
    {
        public bool AreModifiersDown()
        {
            return InputSimulator.AreModifiersDown();
        }

        public IntPtr GetForegroundWindow()
        {
            return InputSimulator.GetForegroundWindow();
        }

        public bool SendCtrlV()
        {
            return InputSimulator.SendCtrlV();
        }
    }
}
