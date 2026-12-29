using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;
using ClipboardBridge.Native;

namespace ClipboardBridge.Native.Tests
{
    internal static class HotkeyManagerTests
    {
        public static void RegistersReplacesAndUnregisters()
        {
            using (var manager = new HotkeyManager())
            {
                List<HotkeyGesture> free = TestUtilities.FindFreeHotkeys(manager, 1, 2);
                HotkeyGesture first = free[0];
                HotkeyGesture second = free[1];

                Assert.True(manager.TryRegister(1, first), "注册空闲热键 " + first + " 应成功");
                Assert.Equal(0, manager.LastError, "成功注册后 LastError 应为 0");

                // 同一 id 重复注册：替换旧组合，不抛异常。
                Assert.True(manager.TryRegister(1, second), "同一 id 重复注册应替换旧组合并返回 true");
                Assert.True(manager.TryRegister(2, first), "被替换的旧组合应立即释放，可被重新注册");

                // 已被占用的组合再次注册：失败返回 false，不抛。
                Assert.False(manager.TryRegister(3, second), "已被其他 id 占用的组合再次注册应返回 false 而不抛异常");
                Assert.NotEqual(0, manager.LastError, "注册已被占用组合时 LastError 应记录 Win32 错误码");

                manager.Unregister(2);
                Assert.True(manager.TryRegister(3, first), "Unregister 后该组合应可重新注册");
                manager.Unregister(3);
                manager.Unregister(3); // 未注册的 id 应忽略

                manager.UnregisterAll();
                Assert.True(manager.TryRegister(4, second), "UnregisterAll 后组合应可重新注册");
                manager.Unregister(4);
                manager.UnregisterAll();

                // 安全网：绕过 Parse 直接构造的非法组合不应进入系统热键表。
                Assert.False(manager.TryRegister(5, new HotkeyGesture(HotkeyModifiers.None, Keys.F9)),
                    "无修饰键的构造组合应被拒绝并返回 false");
                Assert.False(manager.TryRegister(5, new HotkeyGesture(HotkeyModifiers.Control, Keys.None)),
                    "无按键的构造组合应被拒绝并返回 false");

                manager.Dispose();
                Assert.False(manager.TryRegister(6, first), "Dispose 后 TryRegister 应返回 false");
                manager.Unregister(1);
                manager.UnregisterAll();
                manager.Dispose(); // Dispose 幂等
            }

            // 新的管理器可以再次注册同一组合，说明上一个管理器没有残留热键。
            using (var fresh = new HotkeyManager())
            {
                List<HotkeyGesture> free = TestUtilities.FindFreeHotkeys(fresh, 1, 1);
                Assert.True(fresh.TryRegister(1, free[0]), "释放后新的 HotkeyManager 应能注册同一组合");
                fresh.UnregisterAll();
            }
        }

        public static void RaisesHotkeyPressedOnMessageLoopThread()
        {
            using (var manager = new HotkeyManager())
            {
                IntPtr handle = manager.WindowHandle;
                Assert.NotEqual(IntPtr.Zero, handle, "HotkeyManager 应创建隐藏消息窗口");
                Assert.False(TestUtilities.IsWindowVisible(handle), "隐藏消息窗口不应可见");

                IntPtr foregroundBefore = InputSimulator.GetForegroundWindow();
                TestUtilities.PumpFor(50);
                Assert.Equal(foregroundBefore, InputSimulator.GetForegroundWindow(), "创建热键隐藏窗口不应改变前台窗口");

                List<HotkeyGesture> free = TestUtilities.FindFreeHotkeys(manager, 42, 1);
                Assert.True(manager.TryRegister(42, free[0]), "注册测试热键 " + free[0] + " 应成功");

                int count = 0;
                int receivedId = -1;
                int handlerThreadId = -1;
                object senderSeen = null;
                manager.HotkeyPressed += (sender, e) =>
                {
                    Interlocked.Increment(ref count);
                    receivedId = e.Id;
                    handlerThreadId = Thread.CurrentThread.ManagedThreadId;
                    senderSeen = sender;
                };

                // 不向系统注入按键：直接向隐藏窗口投递 WM_HOTKEY，验证“消息→事件”的接线与线程。
                bool posted = TestUtilities.PostMessage(handle, 0x0312, new IntPtr(42), IntPtr.Zero);
                Assert.True(posted, "PostMessage(WM_HOTKEY) 应成功");

                bool raised = TestUtilities.PumpUntil(() => Volatile.Read(ref count) > 0, 2000);
                Assert.True(raised, "收到 WM_HOTKEY 后应触发 HotkeyPressed 事件");
                Assert.Equal(42, receivedId, "HotkeyPressedEventArgs.Id 应等于 WM_HOTKEY 的 wParam");
                Assert.True(ReferenceEquals(senderSeen, manager), "事件 sender 应为 HotkeyManager 实例");
                Assert.Equal(Thread.CurrentThread.ManagedThreadId, handlerThreadId,
                    "HotkeyPressed 应在创建它的消息循环线程触发");

                manager.Unregister(42);
            }
        }
    }
}
