using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace ClipboardBridge.Native.Tests
{
    /// <summary>环境不满足时抛出，用于输出 SKIP 而不是误报 PASS/FAIL。</summary>
    internal sealed class SkipTestException : Exception
    {
        public SkipTestException(string message) : base(message)
        {
        }
    }

    internal sealed class AssertionException : Exception
    {
        public AssertionException(string message) : base(message)
        {
        }
    }

    internal static class Assert
    {
        public static void True(bool condition, string message = null)
        {
            if (!condition)
            {
                throw new AssertionException(message ?? "期望 true，实际为 false。");
            }
        }

        public static void False(bool condition, string message = null)
        {
            if (condition)
            {
                throw new AssertionException(message ?? "期望 false，实际为 true。");
            }
        }

        public static void Equal<T>(T expected, T actual, string message = null)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new AssertionException(Format(message, "期望 <" + Show(expected) + ">，实际 <" + Show(actual) + ">"));
            }
        }

        public static void NotEqual<T>(T notExpected, T actual, string message = null)
        {
            if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            {
                throw new AssertionException(Format(message, "不应等于 <" + Show(notExpected) + ">"));
            }
        }

        public static void NotNull(object value, string message = null)
        {
            if (value == null)
            {
                throw new AssertionException(message ?? "期望非 null，实际为 null。");
            }
        }

        public static void Null(object value, string message = null)
        {
            if (value != null)
            {
                throw new AssertionException(message ?? "期望 null，实际为 <" + Show(value) + ">。");
            }
        }

        public static TException Throws<TException>(Action action, string message = null) where TException : Exception
        {
            if (action == null)
            {
                throw new ArgumentNullException(nameof(action));
            }

            try
            {
                action();
            }
            catch (TException expected)
            {
                return expected;
            }
            catch (Exception other)
            {
                throw new AssertionException(Format(message,
                    "期望抛出 " + typeof(TException).Name + "，实际抛出 " + other.GetType().Name + "：“" + other.Message + "”"));
            }

            throw new AssertionException(Format(message, "期望抛出 " + typeof(TException).Name + "，但没有抛出异常"));
        }

        public static void Skip(string reason)
        {
            throw new SkipTestException(reason ?? "测试条件不满足。");
        }

        private static string Format(string message, string detail)
        {
            return string.IsNullOrEmpty(message) ? detail + "。" : message + " —— " + detail + "。";
        }

        private static string Show(object value)
        {
            if (value == null)
            {
                return "null";
            }
            if (value is string)
            {
                return "\"" + value + "\"";
            }
            return value.ToString();
        }
    }

    internal sealed class TestRunner
    {
        private readonly List<string> _failedNames = new List<string>();
        private int _passed;
        private int _failed;
        private int _skipped;

        public int Passed { get { return _passed; } }
        public int Failed { get { return _failed; } }
        public int Skipped { get { return _skipped; } }

        public void Run(string name, Action test)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                test();
                stopwatch.Stop();
                _passed++;
                Console.WriteLine("[PASS] " + name + " (" + stopwatch.ElapsedMilliseconds + " ms)");
            }
            catch (SkipTestException skip)
            {
                stopwatch.Stop();
                _skipped++;
                Console.WriteLine("[SKIP] " + name + " - " + skip.Message);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _failed++;
                _failedNames.Add(name);
                Console.WriteLine("[FAIL] " + name + " (" + stopwatch.ElapsedMilliseconds + " ms)");
                Console.WriteLine("       " + ex.GetType().Name + ": " + ex.Message);
                if (!(ex is AssertionException))
                {
                    string stack = ex.StackTrace ?? string.Empty;
                    Console.WriteLine("       " + stack.Replace(Environment.NewLine, Environment.NewLine + "       "));
                }
            }
        }

        public int Summarize()
        {
            Console.WriteLine();
            Console.WriteLine("==================================================");
            Console.WriteLine("汇总: 通过 " + _passed + "，失败 " + _failed + "，跳过 " + _skipped + "，共 " + (_passed + _failed + _skipped) + " 项。");
            if (_failed > 0)
            {
                Console.WriteLine("失败项:");
                foreach (string name in _failedNames)
                {
                    Console.WriteLine("  - " + name);
                }
            }
            Console.WriteLine("==================================================");
            return _failed == 0 ? 0 : 1;
        }
    }
}
