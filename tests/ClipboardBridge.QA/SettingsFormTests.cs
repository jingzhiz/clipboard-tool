using System;
using System.Drawing;
using System.Windows.Forms;
using ClipboardBridge.App;
using ClipboardBridge.Core;

namespace ClipboardBridge.QA
{
    /// <summary>
    /// 设置面板验收：单列布局按模式显示对应卡片。
    /// 接收端只显示“接收端 + 通用”，发送端显示“发送端 + 分块发送 + 通用”。
    /// 注意必须在 Show 之后读取 Visible（WinForms 的 Visible getter 受父链影响，
    /// 窗体未显示时恒为 false，曾在 ShowCard 的短路判断里造成隐藏失效）。
    /// </summary>
    internal static class SettingsFormTests
    {
        public static void CardsFollowSelectedMode()
        {
            // 1) 接收端模式：接收端可见，发送端/分块发送隐藏，通用可见。
            using (var form = CreateShownForm(BridgeModes.Receiver))
            {
                AssertCardVisibility(form, "接收端模式", receiver: true, sender: false, chunking: false);

                // 运行中切到发送端再切回来：卡片应随选择联动。
                R.Field<UiSegmented>(form, "_modeSelector").SelectedIndex = 1;
                Application.DoEvents();
                AssertCardVisibility(form, "切到发送端", receiver: false, sender: true, chunking: true);

                R.Field<UiSegmented>(form, "_modeSelector").SelectedIndex = 0;
                Application.DoEvents();
                AssertCardVisibility(form, "切回接收端", receiver: true, sender: false, chunking: false);
            }

            // 2) 发送端模式：发送端 + 分块发送 + 通用可见，接收端隐藏。
            using (var form = CreateShownForm(BridgeModes.Sender))
            {
                AssertCardVisibility(form, "发送端模式", receiver: false, sender: true, chunking: true);
            }
        }

        private static SettingsForm CreateShownForm(string mode)
        {
            var form = new SettingsForm(new AppSettings { Mode = mode });
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-32000, -32000); // 不打扰用户屏幕，只用于布局与可见性判定
            form.Show();
            Application.DoEvents();
            return form;
        }

        private static void AssertCardVisibility(SettingsForm form, string scene, bool receiver, bool sender, bool chunking)
        {
            bool receiverVisible = ViewCardVisible(form, "_receiverCard");
            bool senderVisible = ViewCardVisible(form, "_senderCard");
            bool chunkingVisible = ViewCardVisible(form, "_advancedCard");
            bool generalVisible = ViewCardVisible(form, "_generalCard");

            Check.Equal(receiver, receiverVisible, scene + "：接收端卡片可见性");
            Check.Equal(sender, senderVisible, scene + "：发送端卡片可见性");
            Check.Equal(chunking, chunkingVisible, scene + "：分块发送卡片可见性");
            Check.True(generalVisible, scene + "：通用卡片应始终可见");
        }

        /// <summary>控件自身的可见状态（绕过 Visible getter 的父链计算），用于确认隐藏是真的被设置了。</summary>
        private static bool ViewCardVisible(SettingsForm form, string fieldName)
        {
            Control card = R.Field<Control>(form, fieldName);
            return card.Visible;
        }
    }
}
