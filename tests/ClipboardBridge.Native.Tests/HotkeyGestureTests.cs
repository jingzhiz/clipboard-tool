using System;
using System.Windows.Forms;
using ClipboardBridge.Native;

namespace ClipboardBridge.Native.Tests
{
    internal static class HotkeyGestureTests
    {
        public static void ParsesAndFormats()
        {
            HotkeyGesture gesture = HotkeyGesture.Parse("Ctrl+Alt+V");
            Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Alt, gesture.Modifiers, "Ctrl+Alt+V 的修饰键");
            Assert.Equal(Keys.V, gesture.Key, "Ctrl+Alt+V 的按键");
            Assert.Equal("Ctrl+Alt+V", gesture.ToString(), "Ctrl+Alt+V 的格式化结果");

            gesture = HotkeyGesture.Parse("ctrl + shift + f12");
            Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Shift, gesture.Modifiers, "大小写/空白不敏感的修饰键");
            Assert.Equal(Keys.F12, gesture.Key, "大小写不敏感的按键");
            Assert.Equal("Ctrl+Shift+F12", gesture.ToString(), "Ctrl+Shift+F12 的格式化结果");

            gesture = HotkeyGesture.Parse("Win+Shift+A");
            Assert.Equal(HotkeyModifiers.Shift | HotkeyModifiers.Windows, gesture.Modifiers, "Win+Shift+A 的修饰键");
            Assert.Equal(Keys.A, gesture.Key, "Win+Shift+A 的按键");
            Assert.Equal("Shift+Win+A", gesture.ToString(), "固定顺序为 Ctrl+Alt+Shift+Win+Key");

            gesture = HotkeyGesture.Parse("  ALT + ctrl + Win + shift + F11  ");
            Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Windows,
                gesture.Modifiers, "四个修饰键全部解析");
            Assert.Equal(Keys.F11, gesture.Key, "F11 按键");
            Assert.Equal("Ctrl+Alt+Shift+Win+F11", gesture.ToString(), "四个修饰键的固定顺序");

            gesture = HotkeyGesture.Parse("Windows+Enter");
            Assert.Equal(HotkeyModifiers.Windows, gesture.Modifiers, "Windows 修饰键别名");
            Assert.Equal(Keys.Enter, gesture.Key, "Enter 按键");
            Assert.Equal("Win+Enter", gesture.ToString(), "Windows 格式化为 Win");

            var custom = new HotkeyGesture(HotkeyModifiers.Windows | HotkeyModifiers.Alt, Keys.B);
            Assert.Equal(HotkeyModifiers.Windows | HotkeyModifiers.Alt, custom.Modifiers, "构造函数应保留修饰键");
            Assert.Equal(Keys.B, custom.Key, "构造函数应保留按键");
            Assert.Equal("Alt+Win+B", custom.ToString(), "构造函数组合的固定顺序");
        }

        public static void ParsesShiftOnlyAndVariousKeys()
        {
            // 契约：Parse 允许仅 Shift 的任意修饰键组合；UI 层才限制至少含 Ctrl/Alt/Win。
            HotkeyGesture shiftOnly = HotkeyGesture.Parse("Shift+V");
            Assert.Equal(HotkeyModifiers.Shift, shiftOnly.Modifiers, "仅 Shift 组合应允许解析");
            Assert.Equal(Keys.V, shiftOnly.Key, "仅 Shift 组合的按键");
            Assert.Equal("Shift+V", shiftOnly.ToString(), "仅 Shift 组合的格式化");

            Assert.Equal(HotkeyModifiers.Alt, HotkeyGesture.Parse("Alt+Tab").Modifiers, "仅 Alt 组合");
            Assert.Equal(Keys.Tab, HotkeyGesture.Parse("Alt+Tab").Key, "Alt+Tab 按键");

            // 数字键：输入 0-9，内部映射到 Keys.D0-D9，格式化回 0-9。
            HotkeyGesture digit = HotkeyGesture.Parse("Ctrl+1");
            Assert.Equal(Keys.D1, digit.Key, "数字 1 应映射为 Keys.D1");
            Assert.Equal("Ctrl+1", digit.ToString(), "数字键应格式化为 1 而不是 D1");
            Assert.Equal(Keys.D0, HotkeyGesture.Parse("Ctrl+0").Key, "数字 0 应映射为 Keys.D0");
            Assert.Equal("Ctrl+0", HotkeyGesture.Parse("Ctrl+0").ToString(), "数字 0 的格式化");
            Assert.Equal(Keys.D9, HotkeyGesture.Parse("Alt+D9").Key, "D9 枚举名应可解析");
            Assert.Equal("Alt+9", HotkeyGesture.Parse("Alt+D9").ToString(), "D9 应格式化为 9");

            // 其他 Keys 名。
            Assert.Equal(Keys.Enter, HotkeyGesture.Parse("Ctrl+Enter").Key, "Enter 按键");
            Assert.Equal("Ctrl+Enter", HotkeyGesture.Parse("Ctrl+Enter").ToString(), "Enter 的友好格式化");
            Assert.Equal(Keys.Enter, HotkeyGesture.Parse("Ctrl+Return").Key, "Return 与 Enter 等价");
            Assert.Equal("Ctrl+Enter", HotkeyGesture.Parse("Ctrl+Return").ToString(), "Return 归一化为 Enter");
            Assert.Equal(Keys.Space, HotkeyGesture.Parse("Alt+Space").Key, "Space 按键");
            Assert.Equal(Keys.PageUp, HotkeyGesture.Parse("Windows+PageUp").Key, "PageUp 按键");
            Assert.Equal("Win+PageUp", HotkeyGesture.Parse("Windows+PageUp").ToString(), "Win+PageUp 格式化");
            Assert.Equal(Keys.F24, HotkeyGesture.Parse("Shift+F24").Key, "F24 按键");
            Assert.Equal(Keys.Oemcomma, HotkeyGesture.Parse("Ctrl+Alt+Oemcomma").Key, "Oemcomma 按键");
            Assert.Equal("Ctrl+Alt+Oemcomma", HotkeyGesture.Parse("Ctrl+Alt+Oemcomma").ToString(), "Oemcomma 格式化");
            Assert.Equal(Keys.Insert, HotkeyGesture.Parse("Ctrl+Insert").Key, "Insert 按键");
            Assert.Equal(Keys.Escape, HotkeyGesture.Parse("Ctrl+Shift+Escape").Key, "Escape 按键");
            Assert.Equal(Keys.PrintScreen, HotkeyGesture.Parse("Alt+PrintScreen").Key, "PrintScreen 按键");
        }

        public static void RejectsInvalidInput()
        {
            string[] invalid =
            {
                null,
                "",
                "   ",
                "V",
                "Tab",
                "Ctrl+",
                "+V",
                "Ctrl",
                "Alt",
                "Shift",
                "Win",
                "Ctrl+Nope",
                "Control+Control",
                "Ctrl+Alt",
                "Ctrl+Shift",
                "Ctrl+Win",
                "Ctrl++V",
                "Ctrl+Alt+",
                "Ctrl+Alt+V+Extra",
                "Ctrl+Shift+V+",
                "Ctrl+65",
                "Ctrl+0x41",
                "Ctrl+F25",
                "Ctrl+ControlKey",
                "Ctrl+ShiftKey",
                "Ctrl+LShiftKey",
                "Ctrl+RControlKey",
                "Ctrl+LWin",
                "Ctrl+LButton",
                "Ctrl+RButton",
                "Ctrl+MButton",
                "Ctrl+XButton1",
                "Ctrl+XButton2",
                "Ctrl+Ctrl+V",
                "Control+Control+V",
                "Win+Windows+A",
                "Shift,Alt+V",
                "Ctrl+A,Shift",
                "Tab+Ctrl",
                "Ctrl+Alt+Shift+Win",
                "Ctrl+  "
            };

            foreach (string text in invalid)
            {
                string shown = text == null ? "<null>" : "\"" + text + "\"";
                Assert.Throws<FormatException>(() => HotkeyGesture.Parse(text), "Parse 应拒绝 " + shown);

                HotkeyGesture gesture;
                bool parsed = HotkeyGesture.TryParse(text, out gesture);
                Assert.False(parsed, "TryParse 应拒绝 " + shown);
                Assert.Null(gesture, "TryParse 失败时 gesture 应为 null（" + shown + "）");
            }
        }

        public static void TryParseSemantics()
        {
            HotkeyGesture gesture;
            Assert.True(HotkeyGesture.TryParse("Ctrl+Alt+Shift+F11", out gesture), "TryParse 合法组合应返回 true");
            Assert.NotNull(gesture, "TryParse 成功时 gesture 应非 null");
            Assert.Equal(Keys.F11, gesture.Key, "TryParse 成功时的按键");
            Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, gesture.Modifiers, "TryParse 成功时的修饰键");

            HotkeyGesture failed = new HotkeyGesture(HotkeyModifiers.Control, Keys.A);
            Assert.False(HotkeyGesture.TryParse("NoMod+V", out failed), "TryParse 非法组合应返回 false");
            Assert.Null(failed, "TryParse 失败时应把 gesture 置为 null");
        }

        public static void EqualityAndRoundTrip()
        {
            var constructed = new HotkeyGesture(HotkeyModifiers.Control | HotkeyModifiers.Alt, Keys.V);
            HotkeyGesture parsed = HotkeyGesture.Parse("Alt+Control+V");

            Assert.True(constructed.Equals(parsed), "Equals(HotkeyGesture) 应比较修饰键集合与按键，与顺序无关");
            Assert.True(constructed.Equals((object)parsed), "Equals(object) 应与 Equals(HotkeyGesture) 一致");
            Assert.Equal(constructed.GetHashCode(), parsed.GetHashCode(), "相等对象的哈希码应相同");
            Assert.True(constructed.Equals(constructed), "对象应与自身相等");

            Assert.False(constructed.Equals(HotkeyGesture.Parse("Ctrl+V")), "不同修饰键不应相等");
            Assert.False(constructed.Equals(HotkeyGesture.Parse("Ctrl+Alt+B")), "不同按键不应相等");
            Assert.False(constructed.Equals((HotkeyGesture)null), "Equals((HotkeyGesture)null) 应为 false");
            Assert.False(constructed.Equals((object)null), "Equals((object)null) 应为 false");
            Assert.False(constructed.Equals("Ctrl+Alt+V"), "Equals(其他类型) 应为 false");

            string[] canonical =
            {
                "Ctrl+Alt+V",
                "Ctrl+Shift+F12",
                "Shift+Win+A",
                "Shift+V",
                "Ctrl+Alt+Shift+Win+F11",
                "Ctrl+1",
                "Ctrl+0",
                "Alt+Space",
                "Ctrl+Enter",
                "Win+PageUp",
                "Ctrl+Alt+Oemcomma",
                "Ctrl+Shift+F24"
            };

            foreach (string text in canonical)
            {
                HotkeyGesture first = HotkeyGesture.Parse(text);
                Assert.Equal(text, first.ToString(), "ToString 应输出规范写法");
                HotkeyGesture second = HotkeyGesture.Parse(first.ToString());
                Assert.True(first.Equals(second), "Parse(ToString()) 应还原同一组合：" + text);
                Assert.Equal(first.GetHashCode(), second.GetHashCode(), "往返后哈希码应一致：" + text);
            }
        }
    }
}
