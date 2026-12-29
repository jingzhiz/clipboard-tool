using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardBridge.App;
using ClipboardBridge.Core;
using ClipboardBridge.Native;

namespace ClipboardBridge.QA
{
    /// <summary>
    /// Snipaste 兼容性验收（锁屏下为格式逻辑级模拟；真实截图/Snipaste F3 交互需解锁后实测）。
    /// 关注点：Snipaste 截图复制格式不被富格式规则误跳过；PNG-only 剪贴板仍能打包；
    /// 我方写回/粘贴后剪贴板保留 Bitmap；不占用 Snipaste 默认 F1/F3；不安装键盘钩子拦截 Ctrl+V。
    /// </summary>
    internal static class SnipasteCompatTests
    {
        public static void SnipasteImageFormatsAreNotTreatedAsRichContent()
        {
            string[] variants =
            {
                "DIB+DIBV5+PNG", "DIB+DIBV5+PNG+HTML", "DIB+DIBV5+PNG+HTML+Snipaste", "PNG+Snipaste"
            };

            using (Bitmap image = Images.Opaque(16, 12))
            {
                foreach (string variant in variants)
                {
                    using (var h = new SenderHarness())
                    {
                        DataObject data = SnipasteFixtures.MakeDataObject(
                            image,
                            variant.Contains("HTML"),
                            variant.Contains("Snipaste"));
                        h.Clip.SetExternalData(data);
                        foreach (string format in h.Clip.GetDataObject().GetFormats(false))
                        {
                            Check.False(IsRichFormatName(format), "夹具格式 '" + format + "' 不应属于富格式跳过名单");
                        }

                        h.Handle();

                        Check.Equal(1, h.Clip.WriteCount, "Snipaste 类格式组合（" + variant + "）应触发图片自动打包");
                        Check.True(EnvelopeCodec.LooksLikeEnvelope(h.Clip.TextSnapshot), "应写入信封（" + variant + "）");
                        EnvelopePart part = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                        Check.Equal(TransferKind.Image, part.Kind, "信封类型应为 Image（" + variant + "）");
                        Check.Equal(1, h.Balloons.Count, "应只有一个已打包气泡（" + variant + "）");
                        Check.Contains("已打包", h.Balloons[0].Text, "气泡应为已打包（" + variant + "）");
                        Check.False(h.Balloons[0].Text.Contains("跳过自动打包"), "Snipaste 格式组合不应被当作富文本跳过（" + variant + "）");
                        Check.True(h.Clip.HasImage, "写入后本机剪贴板应保留 Bitmap（" + variant + "）");
                    }
                }
            }
        }

        public static void SenderWriteKeepsBitmapForSnipaste()
        {
            using (var h = new SenderHarness())
            using (Bitmap image = Images.Opaque(21, 13))
            {
                h.Clip.SetExternalData(SnipasteFixtures.MakeDataObject(image, true, true));

                h.Handle();

                Check.Equal(1, h.Clip.WriteCount, "应写入一次");
                Check.True(h.Clip.HasImage, "发送端写入后本机剪贴板应有 Bitmap");
                ClipboardWriteRecord record = h.Clip.LastWrite;
                Check.True(record.HasBitmap, "写入记录应含 Bitmap");
                Check.True(record.Formats.Contains("Bitmap") || record.Formats.Contains("DeviceIndependentBitmap"), "写入记录应声明 Bitmap 类格式");
                Check.True(record.Text != null && EnvelopeCodec.LooksLikeEnvelope(record.Text), "同一 DataObject 应同时带信封文本");
                using (Bitmap native = h.Clip.ImageSnapshot())
                {
                    Check.True(Images.SamePixels(image, native), "保留的位图应与原图一致（Snipaste F3/贴图/普通 Ctrl+V 可用）");
                }

                // 模拟 Snipaste 以 Bitmap 方式读取剪贴板。
                IDataObject data = h.Clip.GetDataObject();
                Check.True(data.GetDataPresent(DataFormats.Bitmap), "Snipaste 读取时应能发现 Bitmap 格式");
                using (Image fromData = data.GetData(DataFormats.Bitmap) as Image)
                {
                    Check.NotNull(fromData, "以 Bitmap 读取应得到图片");
                    Check.Equal(21, fromData.Width, "Snipaste 读到的宽度应一致");
                    Check.Equal(13, fromData.Height, "Snipaste 读到的高度应一致");
                }
            }
        }

        public static void PngOnlyClipboardIsPackedForBothCarriers()
        {
            foreach (bool asByteArray in new[] { false, true })
            {
                using (var h = new SenderHarness())
                using (Bitmap source = Images.Transparent(24, 16))
                {
                    byte[] png = Images.ToPng(source);
                    h.Settings.ImageEncoding = "auto";
                    h.Clip.PngAsByteArray = asByteArray;
                    h.Clip.SetExternalPng(png, "DeviceIndependentBitmap", "DIB", "DIBV5", "HTML Format", "Snipaste");

                    Check.False(h.Clip.ContainsImage(), "夹具应为 PNG-only（ContainsImage=false，byte[]=" + asByteArray + "）");
                    Check.True(h.Clip.HasPng, "夹具应含 PNG 格式");
                    uint before = h.Clip.Sequence;

                    h.Handle();

                    Check.Equal(1, h.Clip.WriteCount, "PNG-only（byte[]=" + asByteArray + "）应触发自动打包");
                    Check.NotEqual(before, h.Clip.Sequence, "写入后序列号应变化");
                    Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "LastOwnSequence 应更新");
                    EnvelopePart part = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                    Check.Equal(TransferKind.Image, part.Kind, "信封类型应为 Image");
                    Check.EndsWith(".png", part.Name, "透明 PNG 应编码为 PNG");

                    TransferPackage package = EnvelopeTools.Assemble(new[] { h.Clip.TextSnapshot }, out _);
                    using (Bitmap decoded = Images.Decode(package.Payload))
                    {
                        Check.Equal(24, decoded.Width, "信封载荷应还原为 24 宽图片");
                        Check.Equal(16, decoded.Height, "信封载荷应还原为 16 高图片");
                        Check.Equal(0, (int)decoded.GetPixel(23, 0).A, "信封载荷应保留透明像素");
                    }

                    Check.True(h.Clip.HasImage, "写入后剪贴板应含 Bitmap（Snipaste 默认可粘贴）");
                    Check.False(h.Clip.HasPng, "当前实现写入后保留 Bitmap、不保留原 PNG 格式（记录现状）");
                    using (Bitmap native = h.Clip.ImageSnapshot())
                    {
                        Check.Equal(24, native.Width, "本机 Bitmap 宽度应为原始尺寸");
                        Check.Equal(16, native.Height, "本机 Bitmap 高度应为原始尺寸");
                        Check.Equal(0, (int)native.GetPixel(23, 0).A, "本机 Bitmap 应保留透明通道");
                    }

                    Check.Equal(1, h.Balloons.Count, "应只有一个已打包气泡");
                    Check.Contains("已打包", h.Balloons[0].Text, "气泡应为已打包");
                    Check.False(h.Balloons[0].Text.Contains("跳过自动打包"), "PNG-only（即使带 HTML/Snipaste 格式）不应被当作富文本跳过");
                    Check.True(h.Clip.PngDataRequests > 0, "应实际读取过 PNG 数据");
                }
            }
        }

        public static void PngOnlyRespectsRichSkipToggleAndCorruption()
        {
            using (var h = new SenderHarness())
            using (Bitmap source = Images.Opaque(10, 10))
            {
                byte[] png = Images.ToPng(source);

                // AutoPackImages=false：PNG-only 也不打包。
                h.Settings.AutoPackImages = false;
                uint sequence = h.Clip.SetExternalPng(png);
                h.Handle();
                Check.Equal(0, h.Clip.WriteCount, "AutoPackImages=false 时 PNG-only 也不应打包");
                Check.Equal(sequence, h.Clip.Sequence, "不应改变剪贴板");
                Check.Equal(0, h.Balloons.Count, "关闭图片打包不应气泡");

                // PNG-only + 富格式：仍应跳过并气泡。
                h.Settings.AutoPackImages = true;
                h.Clip.SetExternalPng(png, "Rich Text Format");
                h.Handle();
                Check.Equal(0, h.Clip.WriteCount, "PNG-only + 富格式应跳过自动打包");
                Check.Equal(1, h.Balloons.Count, "应气泡一次");
                Check.Contains("跳过自动打包", h.Balloons[0].Text, "富格式跳过气泡文案");
                Check.True(h.Clip.HasPng, "跳过时剪贴板原内容应保持");

                // 损坏的 PNG：不打包、不抛、只记日志（不气泡）。
                h.Balloons.Clear();
                sequence = h.Clip.SetExternalPng(new byte[] { 1, 2, 3, 4 });
                Check.DoesNotThrow(() => h.Handle(), "损坏的 PNG 数据不应向调用方抛");
                Check.Equal(0, h.Clip.WriteCount, "损坏 PNG 不应打包");
                Check.Equal(sequence, h.Clip.Sequence, "损坏 PNG 不应改变剪贴板");
                Check.Equal(0, h.Balloons.Count, "损坏 PNG 仅记日志，不气泡（记录现状）");
            }
        }

        public static void PngOnlyEnvelopeRestoresImageOnReceiverAndPastesBitmap()
        {
            using (var sender = new SenderHarness())
            using (Bitmap source = Images.Transparent(18, 11))
            {
                sender.Clip.SetExternalPng(Images.ToPng(source));
                sender.Handle();
                Check.Equal(1, sender.Clip.WriteCount, "PNG-only 应打包");
                Check.True(sender.Clip.HasImage, "发送端写完后剪贴板应有 Bitmap");
                string envelope = sender.Clip.TextSnapshot;

                using (var receiver = new ReceiverHarness())
                {
                    receiver.Engine.HandleEnvelopeText(envelope);
                    CompletedTransfer transfer = receiver.Engine.Latest;
                    Check.NotNull(transfer, "PNG-only 信封应在接收端完成");
                    Check.Equal(TransferKind.Image, transfer.Kind, "接收类型应为 Image");
                    Check.True(File.Exists(transfer.TopLevelPaths[0]), "还原的图片文件应存在");
                    using (Bitmap restored = Images.Decode(File.ReadAllBytes(transfer.TopLevelPaths[0])))
                    {
                        Check.Equal(18, restored.Width, "还原图片宽度应一致");
                        Check.Equal(11, restored.Height, "还原图片高度应一致");
                        Check.Equal(0, (int)restored.GetPixel(17, 0).A, "还原图片透明区域应保留");
                    }

                    receiver.Input.ModifiersDown = false;
                    receiver.Input.SendResult = true;
                    receiver.Clip.SetExternalText(envelope);
                    receiver.Engine.PasteLatest();

                    Check.True(receiver.Clip.HasImage, "PasteLatest 应把图片写入剪贴板");
                    ClipboardWriteRecord record = receiver.Clip.LastWrite;
                    Check.True(record.HasBitmap, "PasteLatest 写入记录应含 Bitmap");
                    Check.True(record.Formats.Contains("Bitmap"), "PasteLatest 写入的格式应声明 Bitmap（可供 Snipaste 粘贴）");
                    using (Bitmap pasted = receiver.Clip.ImageSnapshot())
                    {
                        Check.Equal(18, pasted.Width, "粘贴到剪贴板的图片宽度应一致");
                        Check.Equal(11, pasted.Height, "粘贴到剪贴板的图片高度应一致");
                        Check.Equal(0, (int)pasted.GetPixel(17, 0).A, "粘贴到剪贴板的图片应保留透明通道");
                    }

                    // 模拟 Snipaste 以 Bitmap 方式读取接收端还原结果。
                    IDataObject data = receiver.Clip.GetDataObject();
                    Check.True(data.GetDataPresent(DataFormats.Bitmap), "接收端还原后 Snipaste 应能发现 Bitmap 格式");
                    using (Image fromData = data.GetData(DataFormats.Bitmap) as Image)
                    {
                        Check.NotNull(fromData, "接收端还原后以 Bitmap 读取应得到图片");
                    }

                    Check.True(Pump.Until(() => receiver.Input.SendCtrlVCalls == 1, 1500), "接收端应注入 Ctrl+V");
                }
            }
        }

        public static void DefaultHotkeyDoesNotUseSnipasteF1F3()
        {
            var defaults = new AppSettings();
            Check.Equal("Ctrl+Alt+V", defaults.ReceiverHotkey, "默认接收热键应为 Ctrl+Alt+V");
            HotkeyGesture gesture;
            Check.True(HotkeyGesture.TryParse(defaults.ReceiverHotkey, out gesture), "默认热键应可解析");
            Check.Equal(HotkeyModifiers.Control | HotkeyModifiers.Alt, gesture.Modifiers, "默认热键修饰键应为 Ctrl+Alt");
            Check.Equal(Keys.V, gesture.Key, "默认热键主键应为 V");
            Check.True(gesture.Key != Keys.F1 && gesture.Key != Keys.F3, "默认热键不应占用 Snipaste 的 F1/F3");
            Check.Equal("Ctrl+Alt+V", HotkeyRules.DefaultText, "UI 层默认热键文本应为 Ctrl+Alt+V");

            // Snipaste 默认热键 F1（截图）/F3（贴图）不应出现在我们的任何默认配置里。
            foreach (string text in new[] { defaults.ReceiverHotkey, HotkeyRules.DefaultText })
            {
                HotkeyGesture parsed;
                Check.True(HotkeyGesture.TryParse(text, out parsed), "配置中的热键应可解析");
                Check.True(parsed.Key != Keys.F1 && parsed.Key != Keys.F3, "任何默认配置都不应使用 F1/F3");
            }
        }

        public static void NoCtrlVInterceptionOrKeyboardHooks()
        {
            Assembly app = typeof(BridgeApplicationContext).Assembly;
            Assembly native = typeof(InputSimulator).Assembly;
            var sendInputDeclaringTypes = new List<Type>();

            foreach (Assembly assembly in new[] { app, native })
            {
                foreach (Type type in assembly.GetTypes())
                {
                    foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        DllImportAttribute dllImport = method.GetCustomAttribute<DllImportAttribute>();
                        if (dllImport == null)
                        {
                            continue;
                        }

                        string entry = dllImport.EntryPoint ?? method.Name;
                        Check.False(
                            entry == "SetWindowsHookEx" || entry == "SetWindowsHookExW" || entry == "SetWindowsHookExA"
                            || entry == "CallNextHookEx" || entry == "UnhookWindowsHookEx" || entry == "keybd_event" || entry == "mouse_event",
                            "不应存在低级键盘钩子/旧式按键注入 API：" + type.FullName + "." + entry);

                        if (entry == "SendInput")
                        {
                            sendInputDeclaringTypes.Add(type.DeclaringType ?? type);
                        }

                        if (entry == "RegisterHotKey")
                        {
                            Check.Equal(typeof(HotkeyManager).Assembly, assembly, "RegisterHotKey 应只在 Native 层");
                        }
                    }
                }
            }

            // SendInput 只允许出现在 InputSimulator（仅由热键粘贴路径按需调用，不拦截用户 Ctrl+C/V）。
            Check.True(sendInputDeclaringTypes.Count > 0, "应能通过反射找到 SendInput 声明（用于确认范围）");
            foreach (Type declaring in sendInputDeclaringTypes)
            {
                Check.Equal(typeof(InputSimulator), declaring, "SendInput 只应封装在 InputSimulator 中");
            }

            // 应用代码中没有任何鼠标/键盘钩子拦截或全局按键捕获注册。
            Check.False(typeof(HotkeyManager).GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(m => m.GetCustomAttribute<DllImportAttribute>() != null), "HotkeyManager 不应直接 P/Invoke（统一走 NativeMethods）");
        }

        private static bool IsRichFormatName(string format)
        {
            if (string.IsNullOrEmpty(format))
            {
                return false;
            }

            string[] rich =
            {
                "Rich Text Format", "Embed Source", "Object Descriptor", "Link Source",
                "Link Source Descriptor", "Ole Private Data", "XML Spreadsheet"
            };
            if (rich.Any(r => string.Equals(r, format, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return format.StartsWith("Art::", StringComparison.OrdinalIgnoreCase)
                || format.StartsWith("Microsoft Office", StringComparison.OrdinalIgnoreCase);
        }
    }
}
