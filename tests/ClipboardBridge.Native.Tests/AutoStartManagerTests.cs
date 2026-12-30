using System;
using ClipboardBridge.Native;

namespace ClipboardBridge.Native.Tests
{
    internal static class AutoStartManagerTests
    {
        public static void WritesReadsAndRemovesValue()
        {
            const string exePath = @"C:\Program Files\ClipboardBridge Test\ClipboardBridge.exe";
            string valueName = "ClipboardBridge.Test." + Guid.NewGuid().ToString("N");

            // 低完整性/受限令牌会话（如沙箱）写不了 HKCU Run：跳过而不是误报失败。
            TestUtilities.SkipIfRunKeyNotWritable();

            // 只使用独立 valueName，绝不触碰真实的 "ClipboardBridge" 启动项。
            TestUtilities.DeleteRunValue(valueName);
            try
            {
                Assert.Equal("ClipboardBridge", AutoStartManager.DefaultValueName, "DefaultValueName 应为 ClipboardBridge");
                Assert.False(AutoStartManager.IsEnabled(valueName), "独立测试值初始应不存在（IsEnabled=false）");

                AutoStartManager.SetEnabled(true, exePath, valueName);
                Assert.True(AutoStartManager.IsEnabled(valueName), "SetEnabled(true) 后 IsEnabled 应为 true");
                Assert.Equal("\"" + exePath + "\" --startup", TestUtilities.ReadRunValue(valueName) as string,
                    "HKCU Run 值应严格为 \"exe\" --startup");

                // 重复启用应保持幂等。
                AutoStartManager.SetEnabled(true, exePath, valueName);
                Assert.Equal("\"" + exePath + "\" --startup", TestUtilities.ReadRunValue(valueName) as string,
                    "重复启用后值应保持不变");

                AutoStartManager.SetEnabled(false, exePath, valueName);
                Assert.False(AutoStartManager.IsEnabled(valueName), "SetEnabled(false) 后 IsEnabled 应为 false");
                Assert.Null(TestUtilities.ReadRunValue(valueName), "SetEnabled(false) 应删除启动项值");

                // 停用不存在的值不应抛异常。
                AutoStartManager.SetEnabled(false, exePath, valueName);

                // 再次启用，交给 finally 清理，验证异常/提前退出时也不会残留。
                AutoStartManager.SetEnabled(true, exePath, valueName);
                Assert.True(AutoStartManager.IsEnabled(valueName), "再次启用应成功");
            }
            finally
            {
                TestUtilities.DeleteRunValue(valueName);
            }

            Assert.False(AutoStartManager.IsEnabled(valueName), "清理后测试值不应再存在");
            Assert.Null(TestUtilities.ReadRunValue(valueName), "清理后 HKCU Run 中不应残留测试值");
            Assert.Throws<ArgumentException>(() => AutoStartManager.SetEnabled(true, "", valueName),
                "启用时空可执行文件路径应抛 ArgumentException");
        }
    }
}
