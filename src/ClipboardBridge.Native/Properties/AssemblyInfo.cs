using System.Runtime.CompilerServices;

// 测试工程需要直接校验 Win32 INPUT 结构的内存布局以及隐藏窗口的事件接线。
[assembly: InternalsVisibleTo("ClipboardBridge.Native.Tests")]
