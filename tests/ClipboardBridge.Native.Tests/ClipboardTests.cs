using System;
using System.Threading;
using System.Windows.Forms;
using ClipboardBridge.Native;

namespace ClipboardBridge.Native.Tests
{
    internal static class ClipboardTests
    {
        public static void SequenceReportsValue()
        {
            // 只读调用，不修改剪贴板。若会话无法访问剪贴板则明确跳过。
            uint sequence = ClipboardSequence.Get();
            if (sequence == 0)
            {
                Assert.Skip("当前会话无法访问剪贴板（GetClipboardSequenceNumber 返回 0）。");
            }
            Assert.NotEqual(0u, sequence, "GetClipboardSequenceNumber 在桌面会话中应返回非 0 序列号");
        }

        /// <summary>
        /// 不触碰系统剪贴板：直接向隐藏窗口投递 WM_CLIPBOARDUPDATE，验证消息→事件接线、
        /// 事件参数、线程亲和性、不抢焦点、Dispose 幂等与释放、销毁后可重建。
        /// </summary>
        public static void WatcherMessagePlumbing()
        {
            int count = 0;
            int handlerThreadId = -1;
            object senderSeen = null;
            EventArgs argsSeen = null;

            var watcher = new ClipboardWatcher();
            try
            {
                IntPtr handle = watcher.WindowHandle;
                Assert.NotEqual(IntPtr.Zero, handle, "ClipboardWatcher 应创建隐藏消息窗口");
                Assert.False(TestUtilities.IsWindowVisible(handle), "隐藏消息窗口不应可见");
                IntPtr foregroundBefore = InputSimulator.GetForegroundWindow();

                watcher.ClipboardChanged += (sender, e) =>
                {
                    Interlocked.Increment(ref count);
                    handlerThreadId = Thread.CurrentThread.ManagedThreadId;
                    senderSeen = sender;
                    argsSeen = e;
                };

                Assert.True(TestUtilities.PostMessage(handle, 0x031D, IntPtr.Zero, IntPtr.Zero),
                    "PostMessage(WM_CLIPBOARDUPDATE) 应成功");
                bool raised = TestUtilities.PumpUntil(() => Volatile.Read(ref count) > 0, 2000);
                Assert.True(raised, "收到 WM_CLIPBOARDUPDATE 后应触发 ClipboardChanged 事件");
                Assert.True(ReferenceEquals(senderSeen, watcher), "事件 sender 应为 ClipboardWatcher 实例");
                Assert.True(ReferenceEquals(argsSeen, EventArgs.Empty), "事件参数应为 EventArgs.Empty");
                Assert.Equal(Thread.CurrentThread.ManagedThreadId, handlerThreadId,
                    "ClipboardChanged 应在创建它的消息循环线程触发");
                Assert.Equal(foregroundBefore, InputSimulator.GetForegroundWindow(),
                    "创建隐藏监听窗口不应改变前台窗口（不抢焦点）");

                watcher.Dispose();
                watcher.Dispose(); // 幂等
                Assert.Equal(IntPtr.Zero, watcher.WindowHandle, "Dispose 后隐藏窗口句柄应归零");

                int afterDispose = Volatile.Read(ref count);
                TestUtilities.PumpFor(200);
                Assert.Equal(afterDispose, Volatile.Read(ref count), "Dispose 后不应再触发 ClipboardChanged 事件");
            }
            finally
            {
                watcher.Dispose();
            }

            // 前一个监听窗口销毁后，可以重新创建并继续接收消息。
            int recreatedCount = 0;
            var recreated = new ClipboardWatcher();
            recreated.ClipboardChanged += (sender, e) => Interlocked.Increment(ref recreatedCount);
            try
            {
                Assert.True(TestUtilities.PostMessage(recreated.WindowHandle, 0x031D, IntPtr.Zero, IntPtr.Zero),
                    "重建后的窗口 PostMessage 应成功");
                bool raised = TestUtilities.PumpUntil(() => Volatile.Read(ref recreatedCount) > 0, 2000);
                Assert.True(raised, "Dispose 后重新创建 ClipboardWatcher 应继续响应 WM_CLIPBOARDUPDATE");
            }
            finally
            {
                recreated.Dispose();
            }
        }

        public static void SequenceChanges(ClipboardSnapshot snapshot)
        {
            RequireRestorableClipboard(snapshot);
            try
            {
                uint before = ClipboardSequence.Get();

                TestUtilities.SetClipboardText("ClipboardBridge.Native.Tests seq " + Guid.NewGuid().ToString("N"));
                uint afterFirst = ClipboardSequence.Get();
                Assert.NotEqual(before, afterFirst, "SetClipboard 后剪贴板序列号应变化");
                Assert.NotEqual(0u, afterFirst, "GetClipboardSequenceNumber 在桌面会话中应返回非 0 序列号");

                TestUtilities.SetClipboardText("ClipboardBridge.Native.Tests seq " + Guid.NewGuid().ToString("N"));
                uint afterSecond = ClipboardSequence.Get();
                Assert.NotEqual(afterFirst, afterSecond, "第二次 SetClipboard 后剪贴板序列号应再次变化");
                Assert.NotEqual(0u, afterSecond, "第二次写入后序列号仍应非 0");
            }
            finally
            {
                TestUtilities.RestoreClipboard(snapshot);
            }
        }

        public static void WatcherReceivesNotification(ClipboardSnapshot snapshot)
        {
            RequireRestorableClipboard(snapshot);

            int count = 0;
            int handlerThreadId = -1;
            object senderSeen = null;
            EventArgs argsSeen = null;

            var watcher = new ClipboardWatcher();
            watcher.ClipboardChanged += (sender, e) =>
            {
                Interlocked.Increment(ref count);
                handlerThreadId = Thread.CurrentThread.ManagedThreadId;
                senderSeen = sender;
                argsSeen = e;
            };

            try
            {
                IntPtr foregroundBefore = InputSimulator.GetForegroundWindow();
                TestUtilities.PumpFor(100);
                int baseline = Volatile.Read(ref count);

                TestUtilities.SetClipboardText("ClipboardBridge.Native.Tests watch " + Guid.NewGuid().ToString("N"));
                bool raised = TestUtilities.PumpUntil(() => Volatile.Read(ref count) > baseline, 3000);
                Assert.True(raised, "设置剪贴板文本后应在 3 秒内收到 ClipboardChanged 事件");
                Assert.True(ReferenceEquals(senderSeen, watcher), "事件 sender 应为 ClipboardWatcher 实例");
                Assert.True(ReferenceEquals(argsSeen, EventArgs.Empty), "事件参数应为 EventArgs.Empty");
                Assert.Equal(Thread.CurrentThread.ManagedThreadId, handlerThreadId,
                    "ClipboardChanged 应在创建它的消息循环线程触发");
                Assert.Equal(foregroundBefore, InputSimulator.GetForegroundWindow(),
                    "创建隐藏监听窗口不应改变前台窗口（不抢焦点）");

                watcher.Dispose();
                watcher.Dispose(); // 幂等

                int afterDispose = Volatile.Read(ref count);
                TestUtilities.SetClipboardText("ClipboardBridge.Native.Tests after-dispose " + Guid.NewGuid().ToString("N"));
                TestUtilities.PumpFor(400);
                Assert.Equal(afterDispose, Volatile.Read(ref count), "Dispose 后不应再收到 ClipboardChanged 事件");
            }
            finally
            {
                watcher.Dispose();
                TestUtilities.RestoreClipboard(snapshot);
            }
        }

        public static void WatcherCanBeRecreated(ClipboardSnapshot snapshot)
        {
            RequireRestorableClipboard(snapshot);

            int count = 0;
            var watcher = new ClipboardWatcher();
            watcher.ClipboardChanged += (sender, e) => Interlocked.Increment(ref count);

            try
            {
                int baseline = Volatile.Read(ref count);
                TestUtilities.SetClipboardText("ClipboardBridge.Native.Tests recreate-1 " + Guid.NewGuid().ToString("N"));
                bool raised = TestUtilities.PumpUntil(() => Volatile.Read(ref count) > baseline, 3000);
                Assert.True(raised, "新建的 ClipboardWatcher 应能收到事件");

                watcher.Dispose();
                int afterDispose = Volatile.Read(ref count);
                TestUtilities.SetClipboardText("ClipboardBridge.Native.Tests recreate-2 " + Guid.NewGuid().ToString("N"));
                TestUtilities.PumpFor(300);
                Assert.Equal(afterDispose, Volatile.Read(ref count), "Dispose 后不应再收到事件");
            }
            finally
            {
                watcher.Dispose();
                TestUtilities.RestoreClipboard(snapshot);
            }

            // 前一个实例移除监听并销毁窗口后，可以重新创建并继续监听剪贴板。
            int recreatedCount = 0;
            var recreated = new ClipboardWatcher();
            recreated.ClipboardChanged += (sender, e) => Interlocked.Increment(ref recreatedCount);
            try
            {
                TestUtilities.SetClipboardText("ClipboardBridge.Native.Tests recreate-3 " + Guid.NewGuid().ToString("N"));
                bool raised = TestUtilities.PumpUntil(() => Volatile.Read(ref recreatedCount) > 0, 3000);
                Assert.True(raised, "Dispose 后重新创建 ClipboardWatcher 应能继续收到事件");
            }
            finally
            {
                recreated.Dispose();
                TestUtilities.RestoreClipboard(snapshot);
            }
        }

        private static void RequireRestorableClipboard(ClipboardSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.CanRestore)
            {
                string reason = snapshot != null && !string.IsNullOrEmpty(snapshot.Reason)
                    ? snapshot.Reason
                    : "剪贴板不是可恢复的纯文本";
                Assert.Skip(reason + "；为避免破坏用户剪贴板，跳过会改写剪贴板的真实剪贴板用例。");
            }
        }
    }
}
