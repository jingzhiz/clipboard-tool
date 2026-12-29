using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ClipboardBridge.QA
{
    /// <summary>断言失败（非“测试代码异常”）。</summary>
    internal sealed class CheckFailedException : Exception
    {
        public CheckFailedException(string message)
            : base(message)
        {
        }
    }

    /// <summary>最小断言集：失败抛 CheckFailedException，由 TestRunner 记为 [FAIL]。</summary>
    internal static class Check
    {
        public static void True(bool condition, string message)
        {
            if (!condition)
            {
                throw new CheckFailedException(message);
            }
        }

        public static void False(bool condition, string message)
        {
            True(!condition, message);
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new CheckFailedException(message + "（期望: " + FormatValue(expected) + "；实际: " + FormatValue(actual) + "）");
            }
        }

        public static void NotEqual<T>(T unexpected, T actual, string message)
        {
            if (EqualityComparer<T>.Default.Equals(unexpected, actual))
            {
                throw new CheckFailedException(message + "（不应等于: " + FormatValue(unexpected) + "）");
            }
        }

        public static void Null(object value, string message)
        {
            if (value != null)
            {
                throw new CheckFailedException(message + "（实际: " + FormatValue(value) + "）");
            }
        }

        public static void NotNull(object value, string message)
        {
            if (value == null)
            {
                throw new CheckFailedException(message);
            }
        }

        public static void Contains(string expectedSubstring, string actual, string message)
        {
            if (actual == null || expectedSubstring == null || actual.IndexOf(expectedSubstring, StringComparison.Ordinal) < 0)
            {
                throw new CheckFailedException(message + "（期望包含: " + FormatValue(expectedSubstring) + "；实际: " + FormatValue(actual) + "）");
            }
        }

        public static void NotContains(string unexpectedSubstring, string actual, string message)
        {
            if (actual != null && unexpectedSubstring != null && actual.IndexOf(unexpectedSubstring, StringComparison.Ordinal) >= 0)
            {
                throw new CheckFailedException(message + "（不应包含: " + FormatValue(unexpectedSubstring) + "；实际: " + FormatValue(actual) + "）");
            }
        }

        public static void StartsWith(string expectedPrefix, string actual, string message)
        {
            if (actual == null || expectedPrefix == null || !actual.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                throw new CheckFailedException(message + "（期望前缀: " + FormatValue(expectedPrefix) + "；实际: " + FormatValue(actual) + "）");
            }
        }

        public static void EndsWith(string expectedSuffix, string actual, string message)
        {
            if (actual == null || expectedSuffix == null || !actual.EndsWith(expectedSuffix, StringComparison.Ordinal))
            {
                throw new CheckFailedException(message + "（期望后缀: " + FormatValue(expectedSuffix) + "；实际: " + FormatValue(actual) + "）");
            }
        }

        public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string message)
        {
            T[] e = expected != null ? expected.ToArray() : null;
            T[] a = actual != null ? actual.ToArray() : null;
            if (e == null || a == null || e.Length != a.Length)
            {
                throw new CheckFailedException(message + "（期望: [" + Join(e) + "]；实际: [" + Join(a) + "]）");
            }

            for (int i = 0; i < e.Length; i++)
            {
                if (!EqualityComparer<T>.Default.Equals(e[i], a[i]))
                {
                    throw new CheckFailedException(message + "（第 " + i + " 项不同；期望: [" + Join(e) + "]；实际: [" + Join(a) + "]）");
                }
            }
        }

        public static TException Throws<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException ex)
            {
                return ex;
            }
            catch (Exception ex)
            {
                throw new CheckFailedException(message + "（抛出了 " + ex.GetType().Name + " 而不是 " + typeof(TException).Name + "：" + ex.Message + "）");
            }

            throw new CheckFailedException(message + "（没有抛出 " + typeof(TException).Name + "）");
        }

        public static void DoesNotThrow(Action action, string message)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                throw new CheckFailedException(message + "（抛出 " + ex.GetType().Name + "：" + ex.Message + "）");
            }
        }

        private static string Join<T>(IEnumerable<T> values)
        {
            return values == null ? "<null>" : string.Join(", ", values);
        }

        private static string FormatValue(object value)
        {
            if (value == null)
            {
                return "<null>";
            }

            string text = value as string;
            if (text == null)
            {
                text = value.ToString();
            }

            text = text.Replace("\r", "\\r").Replace("\n", "\\n");
            if (text.Length > 160)
            {
                text = text.Substring(0, 160) + "…(" + text.Length + ")";
            }

            return "\"" + text + "\"";
        }
    }

    /// <summary>极简测试运行器：逐条 PASS/FAIL，汇总；失败时退出码 1。</summary>
    internal sealed class TestRunner
    {
        private readonly List<string> _failures = new List<string>();
        private readonly Stopwatch _total = Stopwatch.StartNew();

        public int Passed { get; private set; }
        public int Failed { get; private set; }
        public int Skipped { get; private set; }

        public void Run(string name, Action test)
        {
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                test();
                Passed++;
                Console.WriteLine("[PASS] " + name + " (" + watch.ElapsedMilliseconds + " ms)");
            }
            catch (Exception ex)
            {
                Failed++;
                string detail = ex is CheckFailedException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
                _failures.Add(name + " -> " + detail);
                Console.WriteLine("[FAIL] " + name + " (" + watch.ElapsedMilliseconds + " ms)");
                Console.WriteLine("       " + detail.Replace("\n", "\n       "));
                if (!(ex is CheckFailedException))
                {
                    Console.WriteLine("       " + (ex.StackTrace ?? string.Empty).Replace("\n", "\n       "));
                }
            }

            Console.Out.Flush();
        }

        public void Skip(string name, string reason)
        {
            Skipped++;
            Console.WriteLine("[SKIP] " + name + " - " + reason);
            Console.Out.Flush();
        }

        public int Summarize()
        {
            Console.WriteLine();
            Console.WriteLine("==================================================");
            Console.WriteLine("汇总: 通过 " + Passed + "，失败 " + Failed + "，跳过 " + Skipped + "，共 "
                + (Passed + Failed + Skipped) + " 项，用时 " + _total.Elapsed.TotalSeconds.ToString("0.0") + " s");
            if (Failed > 0)
            {
                Console.WriteLine("失败列表:");
                foreach (string failure in _failures)
                {
                    Console.WriteLine("  - " + failure);
                }
            }

            Console.WriteLine("==================================================");
            Console.Out.Flush();
            return Failed == 0 ? 0 : 1;
        }
    }

    /// <summary>WinForms 消息泵封装：Timer 需要 DoEvents 才会触发。</summary>
    internal static class Pump
    {
        public static void For(int milliseconds)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < milliseconds)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }

            Application.DoEvents();
        }

        public static bool Until(Func<bool> condition, int timeoutMilliseconds)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (true)
            {
                Application.DoEvents();
                if (condition())
                {
                    return true;
                }

                if (watch.ElapsedMilliseconds >= timeoutMilliseconds)
                {
                    return false;
                }

                Thread.Sleep(5);
            }
        }
    }
}
