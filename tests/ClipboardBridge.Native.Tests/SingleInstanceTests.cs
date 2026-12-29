using System;
using ClipboardBridge.Native;

namespace ClipboardBridge.Native.Tests
{
    internal static class SingleInstanceTests
    {
        public static void DetectsAndReleases()
        {
            string name = @"Local\ClipboardBridge.Native.Tests." + Guid.NewGuid().ToString("N");
            var first = new SingleInstance(name);
            try
            {
                Assert.True(first.IsFirstInstance, "首个实例 IsFirstInstance 应为 true");

                var second = new SingleInstance(name);
                Assert.False(second.IsFirstInstance, "同名第二个实例 IsFirstInstance 应为 false");
                second.Dispose();
                second.Dispose(); // Dispose 幂等

                var thirdWhileFirstAlive = new SingleInstance(name);
                Assert.False(thirdWhileFirstAlive.IsFirstInstance, "首个实例仍存活时新实例不应成为首个实例");
                thirdWhileFirstAlive.Dispose();

                // 不同名称互不影响。
                string otherName = @"Local\ClipboardBridge.Native.Tests." + Guid.NewGuid().ToString("N");
                using (var other = new SingleInstance(otherName))
                {
                    Assert.True(other.IsFirstInstance, "不同互斥体名称应各自成为首个实例");
                }

                first.Dispose();
                first.Dispose(); // Dispose 幂等

                var afterRelease = new SingleInstance(name);
                Assert.True(afterRelease.IsFirstInstance, "首个实例 Dispose 后，同名新实例 IsFirstInstance 应为 true");
                afterRelease.Dispose();
                afterRelease.Dispose();

                var again = new SingleInstance(name);
                Assert.True(again.IsFirstInstance, "重复 Dispose 后新实例仍应为 true");
                again.Dispose();
            }
            finally
            {
                first.Dispose();
            }

            Assert.Throws<ArgumentException>(() => new SingleInstance(null), "null 名称应抛 ArgumentException");
            Assert.Throws<ArgumentException>(() => new SingleInstance(""), "空名称应抛 ArgumentException");
        }
    }
}
