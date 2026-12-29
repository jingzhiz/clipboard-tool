using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardBridge.Native;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 只读的热键捕获文本框：获得焦点后按下组合键，即显示规范化字符串（如 Ctrl+Alt+V）。
    /// 只接受“至少含 Ctrl/Alt/Win 之一 + 字母/数字/F1-F24”的组合：
    /// 仅 Shift 或裸键不拦截（避免吞掉正常输入与大写字母）。
    /// 说明：WinForms 的按键消息不包含 Win 键状态，这里用 GetAsyncKeyState 补充检测；
    /// Win+字母 这类组合大多会被系统外壳先截获，无法保证所有 Win 组合都能被捕获。
    /// </summary>
    internal sealed class HotkeyTextBox : TextBox
    {
        private const int VkLWin = 0x5B;
        private const int VkRWin = 0x5C;
        private const int WmSysChar = 0x0106;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public HotkeyTextBox()
        {
            // 仅视觉外观：无边框、白底、半粗体左对齐，由外层 UiInputFrame 绘制圆角边框与键盘图标。
            // 捕获逻辑（只读、ProcessCmdKey、Win 键检测）保持不变。
            ReadOnly = true;
            TabStop = true;
            ShortcutsEnabled = false;
            BorderStyle = BorderStyle.None;
            BackColor = Color.White;
            ForeColor = UiTheme.TextPrimary;
            Font = UiTheme.BodyStrong;
            TextAlign = HorizontalAlignment.Left;
            Cursor = Cursors.Default;
        }

        /// <summary>当前捕获到的热键（未捕获或外部传入非法文本时为 null）。</summary>
        public HotkeyGesture Gesture { get; private set; }

        public void SetGesture(HotkeyGesture gesture)
        {
            Gesture = gesture;
            Text = gesture != null ? gesture.ToString() : string.Empty;
        }

        /// <summary>无法解析时原样显示，等待用户重新捕获。</summary>
        public void SetTextFallback(string text)
        {
            Gesture = null;
            Text = text ?? string.Empty;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys keyCode = keyData & Keys.KeyCode;

            if (keyCode != Keys.None &&
                !HotkeyRules.IsModifierKey(keyCode) &&
                HotkeyRules.IsAllowedCaptureKey(keyCode))
            {
                HotkeyModifiers modifiers = DetectModifiers(keyData);
                if ((modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0)
                {
                    try
                    {
                        SetGesture(new HotkeyGesture(modifiers, keyCode));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("捕获热键失败：" + ex.Message);
                    }

                    // 吞掉本次组合键，避免 Ctrl+Enter 之类触发对话框按钮。
                    return true;
                }
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message m)
        {
            // 捕获 Alt+按键 时，TranslateMessage 生成的 WM_SYSCHAR 会触发系统提示音；在热键框里直接丢弃。
            if (m.Msg == WmSysChar)
            {
                m.Result = IntPtr.Zero;
                return;
            }

            base.WndProc(ref m);
        }

        private static HotkeyModifiers DetectModifiers(Keys keyData)
        {
            HotkeyModifiers modifiers = HotkeyModifiers.None;
            if ((keyData & Keys.Control) == Keys.Control)
            {
                modifiers |= HotkeyModifiers.Control;
            }

            if ((keyData & Keys.Alt) == Keys.Alt)
            {
                modifiers |= HotkeyModifiers.Alt;
            }

            if ((keyData & Keys.Shift) == Keys.Shift)
            {
                modifiers |= HotkeyModifiers.Shift;
            }

            // WinForms（.NET Framework）的 Keys/ModifierKeys 不表达 Win 键，只能用物理按键状态判断。
            if (IsKeyDown(VkLWin) || IsKeyDown(VkRWin))
            {
                modifiers |= HotkeyModifiers.Windows;
            }

            return modifiers;
        }

        private static bool IsKeyDown(int virtualKey)
        {
            try
            {
                return (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
