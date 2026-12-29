using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 剪贴板写入的唯一入口，负责“自己写入”的抑制状态：
    /// 写入前置 IsWriting=true（期间任何 WM_CLIPBOARDUPDATE 都被忽略），成功后把剪贴板序列号
    /// （platform.GetSequence()，生产实现为 ClipboardSequence.Get()）记录到 LastOwnSequence
    /// （之后该序列号的通知同样被忽略），最后复位 IsWriting。
    /// 所有剪贴板调用都经由注入的 IClipboardPlatform；默认实现为 WinFormsClipboardPlatform。
    /// 只在 UI 线程（STA）使用。
    /// </summary>
    internal sealed class ClipboardAccess
    {
        private readonly IClipboardPlatform _platform;

        /// <summary>生产默认：使用 System.Windows.Forms.Clipboard。</summary>
        public ClipboardAccess()
            : this(null)
        {
        }

        /// <summary>注入平台（QA 测试用假实现）。platform 为 null 时回退到 WinFormsClipboardPlatform。</summary>
        public ClipboardAccess(IClipboardPlatform platform)
        {
            _platform = platform ?? new WinFormsClipboardPlatform();
        }

        /// <summary>本对象使用的剪贴板平台；引擎共享同一个实例。</summary>
        public IClipboardPlatform Platform
        {
            get { return _platform; }
        }

        /// <summary>是否正在执行我们自己的剪贴板写入。</summary>
        public bool IsWriting { get; private set; }

        /// <summary>我们最近一次成功写入后观察到的剪贴板序列号；0 表示尚无自有写入。</summary>
        public uint LastOwnSequence { get; private set; }

        /// <summary>
        /// 用 platform.SetDataObject(data, true, 20, 50) 写入（copy=true：由系统持有副本，调用方随后可释放自建 Bitmap）。
        /// 20 次 × 50ms 的重试用于容忍 Snipaste / 跨屏协作等会短暂占用剪贴板的程序。
        /// 不向外抛异常：失败时返回 false 并通过 error 给出原因。
        /// </summary>
        public bool TryWriteDataObject(DataObject data, out uint sequence, out Exception error)
        {
            sequence = 0;
            error = null;
            if (data == null)
            {
                error = new ArgumentNullException("data");
                return false;
            }

            IsWriting = true;
            try
            {
                _platform.SetDataObject(data, true, 20, 50);
                sequence = _platform.GetSequence();
                LastOwnSequence = sequence;
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
            finally
            {
                IsWriting = false;
            }
        }

        /// <summary>写入纯文本（UnicodeText），用于粘贴后恢复原信封文本。</summary>
        public bool TryWriteText(string text, out uint sequence, out Exception error)
        {
            sequence = 0;
            error = null;
            IsWriting = true;
            try
            {
                // net48 的 Clipboard.SetText 没有内建重试；这里按 10 次 × 50ms 重试，
                // 避免恢复信封时正好撞上其他剪贴板监听程序占用而失败。
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        _platform.SetText(text ?? string.Empty, TextDataFormat.UnicodeText);
                        sequence = _platform.GetSequence();
                        LastOwnSequence = sequence;
                        return true;
                    }
                    catch (ExternalException ex)
                    {
                        if (attempt >= 9)
                        {
                            error = ex;
                            return false;
                        }

                        Thread.Sleep(50);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                        return false;
                    }
                }
            }
            finally
            {
                IsWriting = false;
            }
        }
    }
}
