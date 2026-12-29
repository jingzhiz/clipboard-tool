namespace ClipboardBridge.Native
{
    /// <summary>系统剪贴板序列号：每次剪贴板内容变化都会变化，可用于识别“是否是自己刚写入的内容”。</summary>
    public static class ClipboardSequence
    {
        public static uint Get()
        {
            return NativeMethods.GetClipboardSequenceNumber();
        }
    }
}
