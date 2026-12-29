using System;
using System.Text;
using System.Threading;

namespace ClipboardBridge.Native.Tests
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                return RunAll();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[FATAL] " + ex.GetType().Name + ": " + ex.Message);
                Console.WriteLine(ex.StackTrace);
                return 1;
            }
        }

        private static int RunAll()
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch
            {
                // 某些宿主不允许改控制台编码；不影响测试逻辑。
            }

            Console.WriteLine("==================================================");
            Console.WriteLine("ClipboardBridge.Native 测试");
            Console.WriteLine("CLR " + Environment.Version + " | 进程 " + (IntPtr.Size == 8 ? "x64" : "x86")
                + " | Apartment " + Thread.CurrentThread.GetApartmentState());
            Console.WriteLine("==================================================");
            Console.WriteLine("正在读取剪贴板快照（若剪贴板被占用或会话锁屏，最多等待 "
                + (TestUtilities.ClipboardAccessTimeoutMilliseconds / 1000) + " 秒）...");

            var runner = new TestRunner();
            ClipboardSnapshot snapshot = TestUtilities.CaptureClipboard();
            if (snapshot.CanRestore)
            {
                Console.WriteLine("剪贴板快照: " + (snapshot.WasEmpty
                    ? "当前为空（测试后清空）"
                    : "当前为纯文本 " + (snapshot.Text ?? string.Empty).Length + " 字符（测试后恢复）"));
            }
            else
            {
                Console.WriteLine("剪贴板快照: " + (snapshot.Reason ?? "不可恢复"));
                Console.WriteLine("  → 将跳过会改写真实剪贴板的用例（不破坏用户剪贴板）；合成消息用例仍会运行。");
            }
            Console.WriteLine();

            try
            {
                runner.Run("HotkeyGesture: 解析与固定顺序格式化", HotkeyGestureTests.ParsesAndFormats);
                runner.Run("HotkeyGesture: 仅 Shift 与各类按键名", HotkeyGestureTests.ParsesShiftOnlyAndVariousKeys);
                runner.Run("HotkeyGesture: 拒绝非法输入", HotkeyGestureTests.RejectsInvalidInput);
                runner.Run("HotkeyGesture: TryParse 成功/失败语义", HotkeyGestureTests.TryParseSemantics);
                runner.Run("HotkeyGesture: Equals/GetHashCode/Parse-ToString 往返", HotkeyGestureTests.EqualityAndRoundTrip);

                runner.Run("InputSimulator: Win32 INPUT 结构布局（随进程位数）", InputSimulatorTests.InputStructureLayoutMatchesPlatform);
                runner.Run("InputSimulator: AreModifiersDown/GetForegroundWindow 基本调用", InputSimulatorTests.BasicCalls);

                runner.Run("SingleInstance: 首实例/次实例/Dispose 释放", SingleInstanceTests.DetectsAndReleases);

                runner.Run("AutoStartManager: HKCU Run 独立测试值读写与清理", AutoStartManagerTests.WritesReadsAndRemovesValue);

                runner.Run("HotkeyManager: 注册/替换/释放", HotkeyManagerTests.RegistersReplacesAndUnregisters);
                runner.Run("HotkeyManager: 隐藏窗口与 WM_HOTKEY 事件线程", HotkeyManagerTests.RaisesHotkeyPressedOnMessageLoopThread);

                runner.Run("ClipboardSequence: Get 可调用并返回非 0 序列号", ClipboardTests.SequenceReportsValue);
                runner.Run("ClipboardWatcher: 隐藏窗口与 WM_CLIPBOARDUPDATE 事件接线（合成消息，不写剪贴板）",
                    ClipboardTests.WatcherMessagePlumbing);
                runner.Run("ClipboardSequence: SetClipboard 后序列号变化（真实剪贴板）",
                    () => ClipboardTests.SequenceChanges(snapshot));
                runner.Run("ClipboardWatcher: 真实剪贴板通知、事件线程、Dispose 后静默",
                    () => ClipboardTests.WatcherReceivesNotification(snapshot));
                runner.Run("ClipboardWatcher: Dispose 后重建并继续监听（真实剪贴板）",
                    () => ClipboardTests.WatcherCanBeRecreated(snapshot));
            }
            finally
            {
                TestUtilities.RestoreClipboard(snapshot);
            }

            int exitCode = runner.Summarize();
            Console.WriteLine("退出码: " + exitCode);
            return exitCode;
        }
    }
}
