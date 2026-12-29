using System;
using System.Text;
using System.Windows.Forms;

namespace ClipboardBridge.Native
{
    /// <summary>
    /// 全局热键组合。ToString 固定按 Ctrl+Alt+Shift+Win+Key 顺序输出。
    /// </summary>
    public sealed class HotkeyGesture : IEquatable<HotkeyGesture>
    {
        private static readonly Keys[] ModifierKeys =
        {
            Keys.ShiftKey, Keys.ControlKey, Keys.Menu,
            Keys.LShiftKey, Keys.RShiftKey,
            Keys.LControlKey, Keys.RControlKey,
            Keys.LMenu, Keys.RMenu,
            Keys.LWin, Keys.RWin
        };

        private static readonly Keys[] MouseButtons =
        {
            Keys.LButton, Keys.RButton, Keys.MButton, Keys.XButton1, Keys.XButton2
        };

        public HotkeyGesture(HotkeyModifiers modifiers, Keys key)
        {
            Modifiers = modifiers;
            Key = key & Keys.KeyCode;
        }

        public HotkeyModifiers Modifiers { get; }

        public Keys Key { get; }

        /// <summary>
        /// 解析热键文本，例如 "Ctrl+Alt+V"、"ctrl + shift + f12"、"Win+Shift+A"。
        /// 大小写与空白不敏感；至少需要一个修饰键；仅 Shift 的组合也允许（UI 层再限制）。
        /// 失败抛出 FormatException。
        /// </summary>
        public static HotkeyGesture Parse(string text)
        {
            HotkeyGesture gesture;
            string error;
            if (!TryParseInternal(text, out gesture, out error))
            {
                throw new FormatException(error);
            }
            return gesture;
        }

        public static bool TryParse(string text, out HotkeyGesture gesture)
        {
            string error;
            return TryParseInternal(text, out gesture, out error);
        }

        private static bool TryParseInternal(string text, out HotkeyGesture gesture, out string error)
        {
            gesture = null;
            error = null;

            if (string.IsNullOrWhiteSpace(text))
            {
                error = "热键不能为空。";
                return false;
            }

            string[] parts = text.Split('+');
            if (parts.Length < 2)
            {
                // 形如 "V" 或 "Ctrl"：一定不完整。
                error = "热键格式应为“修饰键+按键”，且至少包含一个修饰键（例如 Ctrl+Alt+V）。";
                return false;
            }

            HotkeyModifiers modifiers = HotkeyModifiers.None;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                string token = parts[i].Trim();
                if (token.Length == 0)
                {
                    error = "热键中存在多余的“+”或为空的部分。";
                    return false;
                }

                HotkeyModifiers modifier;
                if (!TryParseModifier(token, out modifier))
                {
                    error = "无法识别的修饰键“" + token + "”。";
                    return false;
                }

                if ((modifiers & modifier) != 0)
                {
                    error = "修饰键“" + token + "”重复。";
                    return false;
                }
                modifiers |= modifier;
            }

            string keyToken = parts[parts.Length - 1].Trim();
            if (keyToken.Length == 0)
            {
                error = "缺少按键。";
                return false;
            }

            HotkeyModifiers ignored;
            if (TryParseModifier(keyToken, out ignored))
            {
                error = "最后一项必须是按键，不能是修饰键“" + keyToken + "”。";
                return false;
            }

            Keys key;
            if (!TryParseKey(keyToken, out key))
            {
                error = "无法识别或不支持的按键“" + keyToken + "”。";
                return false;
            }

            if (modifiers == HotkeyModifiers.None)
            {
                error = "热键至少需要一个修饰键（Ctrl/Alt/Shift/Win）。";
                return false;
            }

            gesture = new HotkeyGesture(modifiers, key);
            return true;
        }

        private static bool TryParseModifier(string token, out HotkeyModifiers modifier)
        {
            switch (token.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifier = HotkeyModifiers.Control;
                    return true;
                case "alt":
                    modifier = HotkeyModifiers.Alt;
                    return true;
                case "shift":
                    modifier = HotkeyModifiers.Shift;
                    return true;
                case "win":
                case "windows":
                    modifier = HotkeyModifiers.Windows;
                    return true;
                default:
                    modifier = HotkeyModifiers.None;
                    return false;
            }
        }

        private static bool TryParseKey(string token, out Keys key)
        {
            key = Keys.None;
            if (token.Length == 0)
            {
                return false;
            }

            // 数字键 0-9 采用用户熟悉的写法，而不是枚举名 D0-D9。
            if (token.Length == 1 && token[0] >= '0' && token[0] <= '9')
            {
                key = Keys.D0 + (token[0] - '0');
                return true;
            }

            // 拒绝 "65" 这类纯数字写法：Enum.TryParse 会把它们当成任意枚举值。
            bool allDigits = true;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (c < '0' || c > '9')
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits)
            {
                return false;
            }

            // 不允许逗号拼接的多个枚举名，避免出现意料之外的 Flags 组合。
            if (token.IndexOf(',') >= 0)
            {
                return false;
            }

            Keys parsed;
            if (!Enum.TryParse(token, true, out parsed))
            {
                return false;
            }
            if (!IsAllowedKey(parsed))
            {
                return false;
            }

            key = parsed;
            return true;
        }

        private static bool IsAllowedKey(Keys key)
        {
            int value = (int)key;
            if (value <= 0 || value == (int)Keys.KeyCode)
            {
                return false;
            }
            if ((value & ~0xFFFF) != 0)
            {
                return false;
            }
            if (Array.IndexOf(ModifierKeys, key) >= 0)
            {
                return false;
            }
            if (Array.IndexOf(MouseButtons, key) >= 0)
            {
                return false;
            }
            return true;
        }

        /// <summary>固定顺序：Ctrl+Alt+Shift+Win+Key。</summary>
        public override string ToString()
        {
            var builder = new StringBuilder();
            if ((Modifiers & HotkeyModifiers.Control) != 0)
            {
                AppendPart(builder, "Ctrl");
            }
            if ((Modifiers & HotkeyModifiers.Alt) != 0)
            {
                AppendPart(builder, "Alt");
            }
            if ((Modifiers & HotkeyModifiers.Shift) != 0)
            {
                AppendPart(builder, "Shift");
            }
            if ((Modifiers & HotkeyModifiers.Windows) != 0)
            {
                AppendPart(builder, "Win");
            }
            AppendPart(builder, GetKeyDisplayName(Key));
            return builder.ToString();
        }

        private static void AppendPart(StringBuilder builder, string part)
        {
            if (builder.Length > 0)
            {
                builder.Append('+');
            }
            builder.Append(part);
        }

        private static string GetKeyDisplayName(Keys key)
        {
            if (key >= Keys.D0 && key <= Keys.D9)
            {
                return ((int)(key - Keys.D0)).ToString();
            }
            // Keys.Enter 与 Keys.Return 是同一个值；输出更符合直觉的 Enter。
            if (key == Keys.Return)
            {
                return "Enter";
            }
            return key.ToString();
        }

        public bool Equals(HotkeyGesture other)
        {
            if (ReferenceEquals(other, null))
            {
                return false;
            }
            if (ReferenceEquals(other, this))
            {
                return true;
            }
            return Modifiers == other.Modifiers && Key == other.Key;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as HotkeyGesture);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((int)Modifiers * 397) ^ (int)Key;
            }
        }
    }
}
