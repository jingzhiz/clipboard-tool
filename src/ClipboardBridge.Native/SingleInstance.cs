using System;
using System.Threading;

namespace ClipboardBridge.Native
{
    /// <summary>
    /// 基于命名 Mutex 的单实例检测。IsFirstInstance 由创建 Mutex 时的 createdNew 决定。
    /// </summary>
    public sealed class SingleInstance : IDisposable
    {
        private Mutex _mutex;
        private bool _disposed;

        public SingleInstance(string mutexName)
        {
            if (string.IsNullOrEmpty(mutexName))
            {
                throw new ArgumentException("互斥体名称不能为空。", nameof(mutexName));
            }

            bool createdNew;
            Mutex mutex = new Mutex(false, mutexName, out createdNew);
            if (createdNew)
            {
                _mutex = mutex;
                IsFirstInstance = true;
            }
            else
            {
                // 后续实例不保留句柄：这样首个实例退出后，不会因为本实例仍持有句柄
                // 而让更晚启动的实例被误判为“已有实例在运行”。
                mutex.Dispose();
                _mutex = null;
                IsFirstInstance = false;
            }
        }

        public bool IsFirstInstance { get; }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Mutex mutex = _mutex;
            _mutex = null;
            if (mutex != null)
            {
                mutex.Dispose();
            }
        }
    }
}
