using System;
using System.Threading;
using System.Windows.Forms;
using ClipboardBridge.Core;
using ClipboardBridge.Native;

namespace ClipboardBridge.App
{
    internal static class Program
    {
        private const string InstanceMutexName = @"Local\ClipboardBridge.SingleInstance";

        [STAThread]
        private static void Main(string[] args)
        {
            bool startedByAutoStart = args != null && Array.Exists(args, a => string.Equals(a, "--startup", StringComparison.OrdinalIgnoreCase));

            // 先装好全局异常处理与视觉样式，再创建任何窗口/互斥体。
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += OnThreadException;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

            SingleInstance singleInstance = null;
            try
            {
                singleInstance = new SingleInstance(InstanceMutexName);
                if (!singleInstance.IsFirstInstance)
                {
                    // 已有一个实例：开机自启动触发的静默退出；手动再次启动则提示后退出。
                    if (!startedByAutoStart)
                    {
                        try
                        {
                            MessageBox.Show("剪贴桥已在运行（见系统托盘）", "剪贴桥", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                        catch
                        {
                            // 无交互桌面时无法弹窗，直接退出即可。
                        }
                    }

                    return;
                }

                BridgePaths.EnsureDirectories();

                // 唯一常驻界面是托盘图标：ApplicationContext 没有 MainForm，不会出现主窗口。
                using (var context = new BridgeApplicationContext(startedByAutoStart))
                {
                    Application.Run(context);
                }
            }
            catch (Exception ex)
            {
                Log.Error("启动或运行失败", ex);
                try
                {
                    MessageBox.Show("剪贴桥无法启动：" + ex.Message, "剪贴桥", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                catch
                {
                    // 没有交互桌面时忽略。
                }
            }
            finally
            {
                try
                {
                    singleInstance?.Dispose();
                }
                catch
                {
                    // 互斥体释放失败不影响退出。
                }
            }
        }

        private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            Log.Error("UI 线程未处理异常", e.Exception);
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Log.Error("未处理的后台线程异常（isTerminating=" + e.IsTerminating + "）", e.ExceptionObject as Exception);
        }
    }
}
