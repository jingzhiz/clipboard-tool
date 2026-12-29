using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using ClipboardBridge.App;
using ClipboardBridge.Core;
using ClipboardBridge.Native;

namespace ClipboardBridge.QA
{
    /// <summary>
    /// BridgeApplicationContext 验收：真实构造托盘上下文（注入假剪贴板/假输入），
    /// 通过反射触发私有通知/切换/设置应用入口，验证启动落盘、通知去抖、重试、自有写入抑制、热键生命周期与菜单状态。
    /// </summary>
    internal static class ContextTests
    {
        private const string ReceiverHotkey = QaEnv.HotkeyText;

        // ------------------------------------------------------------------
        // 工具
        // ------------------------------------------------------------------
        private static void ResetDataDirectory()
        {
            TryDeleteFile(BridgePaths.SettingsPath);
            TryDeleteFile(BridgePaths.LogPath);
            try
            {
                if (Directory.Exists(BridgePaths.ReceivedDirectory))
                {
                    Directory.Delete(BridgePaths.ReceivedDirectory, true);
                }
            }
            catch
            {
                // 清理失败不影响测试逻辑（可能被资源管理器占用）。
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 忽略。
            }
        }

        private static void WriteSettings(Action<AppSettings> mutate)
        {
            var settings = new AppSettings
            {
                Mode = BridgeModes.Receiver,
                ReceiverHotkey = ReceiverHotkey,
                RestoreClipboardAfterPaste = false
            };
            mutate(settings);
            new SettingsStore(BridgePaths.SettingsPath).Save(settings);
        }

        private static string ReadLog()
        {
            return File.Exists(BridgePaths.LogPath) ? File.ReadAllText(BridgePaths.LogPath) : string.Empty;
        }

        private static void NotifyClipboardChanged(BridgeApplicationContext context)
        {
            R.Call(context, "OnClipboardChanged", null, EventArgs.Empty);
        }

        private static Dictionary<int, HotkeyGesture> RegisteredHotkeys(BridgeApplicationContext context)
        {
            object manager = R.Field(context, "_hotkeys");
            if (manager == null)
            {
                return new Dictionary<int, HotkeyGesture>();
            }

            object dictionary = R.Field(manager, "_registered");
            return dictionary as Dictionary<int, HotkeyGesture> ?? new Dictionary<int, HotkeyGesture>();
        }

        private static bool IsHotkeyFree(HotkeyGesture gesture)
        {
            using (var manager = new HotkeyManager())
            {
                const int probeId = 90210;
                if (!manager.TryRegister(probeId, gesture))
                {
                    return false;
                }

                manager.Unregister(probeId);
                return true;
            }
        }

        private static string UniqueWorkFolder(out byte[] data)
        {
            string folder = Path.Combine(Fixtures.Unique("ctx"), "资料 目录");
            data = Fixtures.Random(4096, 71);
            Fixtures.Write(Path.Combine(folder, "文件 一.bin"), data);
            Fixtures.Write(Path.Combine(folder, "说明.txt"), Fixtures.Utf8("上下文测试"));
            return folder;
        }

        // ------------------------------------------------------------------
        // 启动 / 设置 / 无主窗口
        // ------------------------------------------------------------------
        public static void SettingsFileGeneratedAtStartupAndConstructIsRepeatable()
        {
            ResetDataDirectory();
            var clip = new FakeClipboardPlatform();
            var input = new FakeInputPlatform();
            BridgeApplicationContext first = null;
            BridgeApplicationContext second = null;
            try
            {
                first = new BridgeApplicationContext(false, clip, input);

                Check.True(File.Exists(BridgePaths.SettingsPath), "首次构造后应在隔离目录生成 settings.json");
                string raw = File.ReadAllText(BridgePaths.SettingsPath);
                Check.True(Regex.IsMatch(raw, "\"mode\"\\s*:\\s*\"receiver\""), "settings.json 应使用 camelCase 字段并写入默认模式 receiver");
                Check.True(Regex.IsMatch(raw, "\"receiverHotkey\"\\s*:\\s*\"Ctrl\\+Alt\\+V\""), "settings.json 应写入默认热键 Ctrl+Alt+V");
                Check.True(Regex.IsMatch(raw, "\"autoPackFiles\"\\s*:\\s*true"), "settings.json 应写入默认 AutoPackFiles=true");
                Check.True(Regex.IsMatch(raw, "\"restoreClipboardAfterPaste\"\\s*:\\s*true"), "settings.json 应写入默认 RestoreClipboardAfterPaste=true");
                AppSettings saved = new SettingsStore(BridgePaths.SettingsPath).Load();
                Check.Equal(BridgeModes.Receiver, saved.Mode, "settings.json 默认模式应为 receiver");
                Check.Equal("Ctrl+Alt+V", saved.ReceiverHotkey, "settings.json 默认热键应为 Ctrl+Alt+V");
                Check.True(saved.AutoPackFiles, "默认 AutoPackFiles=true");
                Check.True(saved.AutoPackImages, "默认 AutoPackImages=true");
                Check.True(saved.RestoreClipboardAfterPaste, "默认 RestoreClipboardAfterPaste=true");
                Check.False(saved.AllowExecutablePaste, "默认 AllowExecutablePaste=false");
                Check.False(saved.AutoStart, "默认 AutoStart=false");

                Check.Null(first.MainForm, "上下文不应有主窗口（MainForm 为 null）");
                List<IntPtr> visible = WindowProbe.VisibleTopLevelWindows(Process.GetCurrentProcess().Id);
                Check.Equal(0, visible.Count, "上下文不应创建可见顶层窗口（实际 " + visible.Count + " 个）");
                var tray = R.Field<NotifyIcon>(first, "_tray");
                Check.NotNull(tray, "应创建托盘图标");
                Check.True(tray.Visible, "托盘图标应可见");
                Check.Contains("接收端", tray.Text, "托盘文本应标明当前模式");
                Check.True(((ToolStripMenuItem)R.Field(first, "_receiverItem")).Checked, "接收端菜单项应勾选");

                // 重复构造（第二个上下文会遇到热键已被第一个占用）：不得崩溃、不得弹模态框。
                second = new BridgeApplicationContext(false, clip, input);
                Check.Null(second.MainForm, "重复构造的上下文也不应有主窗口");
                object warning = R.Field(second, "_startupWarning");
                Check.True(warning == null || ((string)warning).Contains("热键注册失败"),
                    "热键被占用时第二个实例只应记录启动告警，实际: " + (warning ?? "<null>"));
                Check.Equal(BridgeModes.Receiver, R.Field<AppSettings>(second, "_settings").Mode, "重复构造仍应按接收端运行");

                Check.DoesNotThrow(() => second.Dispose(), "second.Dispose 不应抛");
                Check.DoesNotThrow(() => second.Dispose(), "重复 Dispose 不应抛");
                second = null;
                Check.DoesNotThrow(() => first.Dispose(), "first.Dispose 不应抛");
                Check.DoesNotThrow(() => first.Dispose(), "重复 Dispose 不应抛");
                first = null;
            }
            finally
            {
                if (second != null)
                {
                    try { second.Dispose(); } catch { }
                }

                if (first != null)
                {
                    try { first.Dispose(); } catch { }
                }
            }
        }

        public static void StartupWithOccupiedHotkeyDegradesGracefully()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Receiver;
                s.ReceiverHotkey = ReceiverHotkey;
            });

            HotkeyGesture gesture = HotkeyGesture.Parse(ReceiverHotkey);
            var blocker = new HotkeyManager();
            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            {
                if (!blocker.TryRegister(777, gesture))
                {
                    blocker.Dispose();
                    Console.WriteLine("       [NOTE] 无法占用测试热键 " + ReceiverHotkey + "，跳过启动占用失败用例");
                    return;
                }

                using (var context = new BridgeApplicationContext(false, clip, input))
                {
                    Check.Null(context.MainForm, "热键被占用时不应创建主窗口");
                    Check.Null(R.Field(context, "_activeHotkey"), "热键被占用时 _activeHotkey 应为 null");
                    Check.Equal(0, RegisteredHotkeys(context).Count, "不应有已注册热键");
                    object warning = R.Field(context, "_startupWarning");
                    Check.NotNull(warning, "应设置启动告警（稍后气泡提示）");
                    Check.Contains("热键注册失败", (string)warning, "启动告警文案");
                    Check.Equal(BridgeModes.Receiver, R.Field<AppSettings>(context, "_settings").Mode, "仍应以接收端模式运行");
                    var warningTimer = R.Field<Timer>(context, "_startupWarningTimer");
                    Check.True(warningTimer.Enabled, "启动告警应通过延时气泡提示");
                    Check.Contains("注册热键失败", ReadLog(), "日志应记录热键注册失败");
                    Check.False(R.Field<ToolStripMenuItem>(context, "_pasteItem").Enabled, "无接收时“粘贴最近接收”应禁用");
                }
            }

            // 占用释放后，新上下文应能注册成功。
            blocker.Dispose();
            using (var clip2 = new FakeClipboardPlatform())
            using (var input2 = new FakeInputPlatform())
            using (var context2 = new BridgeApplicationContext(false, clip2, input2))
            {
                Check.NotNull(R.Field(context2, "_activeHotkey"), "占用释放后新上下文应成功注册热键");
                Dictionary<int, HotkeyGesture> registered = RegisteredHotkeys(context2);
                Check.Equal(1, registered.Count, "应只注册 1 个全局热键");
                Check.True(registered.ContainsKey(1), "热键应使用固定 id=1");
                Check.Equal(gesture, registered[1], "注册的应为设置中的热键");
                Check.True(registered[1].Key != Keys.F1 && registered[1].Key != Keys.F3, "不应注册 Snipaste 的 F1/F3");
                Check.Null(R.Field(context2, "_startupWarning"), "注册成功不应有启动告警");
            }
        }

        // ------------------------------------------------------------------
        // 剪贴板通知（发送端）
        // ------------------------------------------------------------------
        public static void SenderAutoPacksOnNotificationAndIgnoresOwnWrites()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Sender;
                s.ChunkingEnabled = false;
                s.AutoPackFiles = true;
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                Check.Equal(0, RegisteredHotkeys(context).Count, "发送端启动不应注册任何全局热键");

                string folder = UniqueWorkFolder(out _);
                clip.SetExternalFiles(folder);
                NotifyClipboardChanged(context);

                Check.True(Pump.Until(() => clip.WriteCount >= 1, 3000), "发送端应在剪贴板通知后自动打包并写入信封");
                Check.Equal(1, clip.WriteCount, "应只写入一次");
                EnvelopePart part = EnvelopeTools.ParsePart(clip.TextSnapshot);
                Check.Equal(TransferKind.Files, part.Kind, "信封类型应为 Files");
                Check.True(clip.HasFileDropList, "写入后本机剪贴板应仍保留 FileDrop");
                uint ownSequence = AccessOf(context).LastOwnSequence;
                Check.Equal(clip.Sequence, ownSequence, "上下文应记录自有写入序列号");
                Check.Equal(1, clip.ExternalSets, "外部复制计数应仍为 1");

                // 系统对我方写入发出的通知（sequence == LastOwnSequence）必须被忽略，不能循环打包。
                NotifyClipboardChanged(context);
                Pump.For(300);
                Check.Equal(1, clip.WriteCount, "自己写入触发的通知应被忽略，不应循环打包");
                Check.Equal(ownSequence, clip.Sequence, "忽略自有通知不应改变剪贴板");
                Check.Equal(1, clip.ExternalSets, "忽略自有通知不应被当作外部复制");

                // 同一外部序列号的重复通知应被去重。
                clip.SetExternalFiles(folder);
                NotifyClipboardChanged(context);
                NotifyClipboardChanged(context);
                Check.True(Pump.Until(() => clip.WriteCount >= 2, 3000), "新的外部复制应再次触发打包");
                Pump.For(300);
                Check.Equal(2, clip.WriteCount, "同一序列号的重复通知只应处理一次");
                EnvelopePart part2 = EnvelopeTools.ParsePart(clip.TextSnapshot);
                Check.NotEqual(part.Id, part2.Id, "每次打包应生成新的信封 Id");
                Check.Equal(2, clip.ExternalSets, "应只有两次外部复制（我们的写入不算外部复制）");
            }
        }

        public static void SenderAbortsWhenSequenceChangesDuringPacking()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Sender;
                s.ChunkingEnabled = false;
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                string folder = UniqueWorkFolder(out _);
                clip.SetExternalFiles(folder);
                // 读取 FileDrop 之后（打包完成之前）用户又复制了新内容，并触发通知。
                clip.AfterGetFileDropList = () =>
                {
                    clip.SetExternalText("用户又复制的新内容");
                    NotifyClipboardChanged(context);
                };

                NotifyClipboardChanged(context);

                Check.True(Pump.Until(() => clip.TextSnapshot == "用户又复制的新内容", 1500), "外部复制应替换剪贴板");
                Pump.For(300);
                Check.Equal(0, clip.WriteCount, "打包期间序列号变化时应放弃写入信封");
                Check.Equal("用户又复制的新内容", clip.TextSnapshot, "新内容不应被旧文件包覆盖");
                Check.Equal(0u, AccessOf(context).LastOwnSequence, "放弃写入不应记录 LastOwnSequence");
                Check.False(clip.HasFileDropList, "剪贴板应保持为用户新复制的纯文本");
            }
        }

        public static void SenderReadRetriesOnExternalException()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Sender;
                s.ChunkingEnabled = false;
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                string folder = UniqueWorkFolder(out _);

                // 前两次读取被占用，第三次成功。
                clip.SetExternalFiles(folder);
                clip.FailFileDropListReads = 2;
                NotifyClipboardChanged(context);

                Check.True(Pump.Until(() => clip.WriteCount >= 1, 4000), "读取被占用重试后应最终打包成功");
                Check.Equal(0, clip.FailFileDropListReads, "应恰好消耗两次失败读取");
                Check.Equal(1, clip.WriteCount, "重试只应成功写入一次");
                string log = ReadLog();
                Check.Contains("第 1 次重试", log, "日志应记录第 1 次重试");
                Check.Contains("第 2 次重试", log, "日志应记录第 2 次重试");

                // 始终被占用：重试 3 次后放弃（共 4 次读取），不崩溃、不写入。
                clip.SetExternalFiles(folder);
                clip.FailFileDropListReads = 10;
                NotifyClipboardChanged(context);
                Check.True(Pump.Until(() => clip.FailFileDropListReads == 6, 4000), "持续被占用时应重试 3 次后放弃（共 4 次读取）");
                Pump.For(200);
                Check.Equal(6, clip.FailFileDropListReads, "最多重试 3 次（共 4 次读取）");
                Check.Equal(1, clip.WriteCount, "持续被占用不应写入");
                log = ReadLog();
                Check.Contains("重试 3 次后放弃", log, "日志应记录放弃读取");

                // 故障恢复后，新的外部复制仍应正常处理。
                clip.FailFileDropListReads = 0;
                clip.SetExternalFiles(folder);
                NotifyClipboardChanged(context);
                Check.True(Pump.Until(() => clip.WriteCount >= 2, 3000), "恢复后应继续处理新的复制事件");
                Check.Equal(2, clip.WriteCount, "恢复后应成功写入一次");
            }
        }

        private static ClipboardAccess AccessOf(BridgeApplicationContext context)
        {
            return (ClipboardAccess)R.Field(context, "_clip");
        }

        // ------------------------------------------------------------------
        // 剪贴板通知（接收端）
        // ------------------------------------------------------------------
        public static void ReceiverHandlesEnvelopeAndIgnoresOwnWrites()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Receiver;
                s.RestoreClipboardAfterPaste = false;
                s.ReceiverHotkey = ReceiverHotkey;
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                var receiver = R.Field<ReceiverEngine>(context, "_receiver");
                string message = "来自外网的消息";
                string envelope = EnvelopeCodec.EncodeParts(
                    new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes(message) }, 0)[0];

                clip.SetExternalText(envelope);
                NotifyClipboardChanged(context);

                Check.True(Pump.Until(() => receiver.HasCompleted, 3000), "接收端应识别剪贴板信封并完成接收");
                Check.Equal(1, receiver.RecentTransfers.Count, "应只有一条接收记录");
                Check.Equal(message, receiver.Latest.TextContent, "文本应正确还原");

                var pasteItem = R.Field<ToolStripMenuItem>(context, "_pasteItem");
                Check.True(pasteItem.Enabled, "接收完成后“粘贴最近接收”菜单应启用");
                Check.Contains("粘贴最近接收", pasteItem.Text, "菜单文案");
                Check.Contains(ReceiverHotkey, pasteItem.Text, "菜单应显示当前热键");
                Check.True(R.Field<ToolStripMenuItem>(context, "_receiverItem").Checked, "接收端菜单项应勾选");
                Check.False(R.Field<ToolStripMenuItem>(context, "_senderItem").Checked, "发送端菜单项不应勾选");
                Check.Contains("接收端", R.Field<NotifyIcon>(context, "_tray").Text, "托盘文本应标明接收端");

                // 通过“粘贴最近接收”菜单入口触发：剪贴板当前模拟为信封文本。
                input.ModifiersDown = false;
                input.SendResult = true;
                clip.SetExternalText(envelope);
                R.Call(context, "OnPasteMenuItemClick");

                Check.Equal(message, clip.TextSnapshot, "菜单粘贴应把原生文本写入剪贴板");
                uint ownSequence = AccessOf(context).LastOwnSequence;
                Check.Equal(clip.Sequence, ownSequence, "LastOwnSequence 应为本次写入后的序列号");

                // 模拟系统对我方写入发出的通知：应被忽略，不重复接收、不额外写入。
                NotifyClipboardChanged(context);
                Pump.For(250);
                Check.Equal(1, receiver.RecentTransfers.Count, "自己写入触发的通知不应导致重复接收");
                Check.Equal(message, clip.TextSnapshot, "原生文本应保持不变");
                Check.Equal(1, clip.WriteCount, "不应发生额外写入");
                Check.True(Pump.Until(() => input.SendCtrlVCalls == 1, 1500), "菜单入口应完成一次注入");
                Check.Equal(message, clip.TextSnapshot, "Restore=false 时剪贴板应保持原生文本");

                // 热键入口（id=1）与错误 id。
                clip.SetExternalText(envelope);
                R.Call(context, "OnHotkeyPressed", null, new HotkeyPressedEventArgs(1));
                Check.Equal(message, clip.TextSnapshot, "热键入口应把原生文本写入剪贴板");
                Check.True(Pump.Until(() => input.SendCtrlVCalls == 2, 1500), "热键入口应完成注入");
                clip.SetExternalText("不应被热键处理");
                R.Call(context, "OnHotkeyPressed", null, new HotkeyPressedEventArgs(99));
                Pump.For(200);
                Check.Equal("不应被热键处理", clip.TextSnapshot, "非本程序 id 的热键事件不应触发粘贴");
                Check.Equal(2, input.SendCtrlVCalls, "错误 id 不应额外注入");

                // 同一信封再次由外部复制（新序列号）：按 Id 去重，不应重复完成。
                clip.SetExternalText(envelope);
                NotifyClipboardChanged(context);
                Pump.For(250);
                Check.Equal(1, receiver.RecentTransfers.Count, "重复完整信封不应重复落盘/入队");
            }
        }

        public static void ReceiverReadRetriesOnExternalException()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Receiver;
                s.RestoreClipboardAfterPaste = false;
                s.ReceiverHotkey = ReceiverHotkey;
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                var receiver = R.Field<ReceiverEngine>(context, "_receiver");
                string message = "重试后收到的消息";
                string envelope = EnvelopeCodec.EncodeParts(
                    new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes(message) }, 0)[0];

                clip.SetExternalText(envelope);
                clip.FailTextReads = 2;
                NotifyClipboardChanged(context);

                Check.True(Pump.Until(() => receiver.HasCompleted, 4000), "读取被占用重试后应成功识别信封");
                Check.Equal(0, clip.FailTextReads, "应恰好消耗两次失败读取");
                Check.Equal(message, receiver.Latest.TextContent, "文本应正确还原");
                Check.Contains("第 2 次重试", ReadLog(), "日志应记录读取重试");

                // 持续被占用：重试 3 次后放弃（再消耗 4 次失败读取），不崩溃。
                string envelope2 = EnvelopeCodec.EncodeParts(
                    new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("第二条") }, 0)[0];
                clip.SetExternalText(envelope2);
                clip.FailTextReads = 10;
                NotifyClipboardChanged(context);
                Check.True(Pump.Until(() => clip.FailTextReads == 6, 4000), "持续被占用应重试 3 次后放弃");
                Pump.For(200);
                Check.Equal(6, clip.FailTextReads, "最多重试 3 次（共 4 次读取）");
                Check.Equal(1, receiver.RecentTransfers.Count, "持续失败不应新增接收记录");
                clip.FailTextReads = 0;

                clip.SetExternalText(envelope2);
                NotifyClipboardChanged(context);
                Check.True(Pump.Until(() => receiver.RecentTransfers.Count == 2, 3000), "故障恢复后应能继续接收");
                Check.Equal("第二条", receiver.Latest.TextContent, "恢复后文本应正确");
            }
        }

        // ------------------------------------------------------------------
        // 热键生命周期 / 设置应用 / 菜单状态
        // ------------------------------------------------------------------
        public static void ModeSwitchRegistersAndUnregistersHotkey()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Sender;
                s.ReceiverHotkey = ReceiverHotkey;
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                Check.Equal(0, RegisteredHotkeys(context).Count, "发送端启动不应注册热键");
                Check.True(R.Field<ToolStripMenuItem>(context, "_senderItem").Checked, "发送端菜单项应勾选");
                Check.Contains("发送端", R.Field<NotifyIcon>(context, "_tray").Text, "托盘文本应标明发送端");
                Check.False(R.Field<ToolStripMenuItem>(context, "_pasteItem").Enabled, "发送端时“粘贴最近接收”应禁用");

                HotkeyGesture gesture = HotkeyGesture.Parse(ReceiverHotkey);
                if (!IsHotkeyFree(gesture))
                {
                    Console.WriteLine("       [NOTE] 当前环境无法注册 " + ReceiverHotkey + "，跳过 SwitchMode 热键成功路径断言（失败路径由启动占用用例覆盖）");
                    return;
                }

                // 发送端 → 接收端：注册热键、保存模式、更新菜单。
                R.Call(context, "SwitchMode", BridgeModes.Receiver);
                Dictionary<int, HotkeyGesture> registered = RegisteredHotkeys(context);
                Check.Equal(1, registered.Count, "切到接收端后应注册 1 个全局热键");
                Check.True(registered.ContainsKey(1), "热键应使用固定 id=1");
                Check.Equal(gesture, registered[1], "注册的应为设置中的热键");
                Check.True(registered[1].Key != Keys.F1 && registered[1].Key != Keys.F3, "不应注册 Snipaste 的 F1/F3");
                Check.Equal(gesture, R.Field<HotkeyGesture>(context, "_activeHotkey"), "_activeHotkey 应更新");
                AppSettings saved = new SettingsStore(BridgePaths.SettingsPath).Load();
                Check.Equal(BridgeModes.Receiver, saved.Mode, "切换后 settings.json 应保存 receiver");
                Check.True(R.Field<ToolStripMenuItem>(context, "_receiverItem").Checked, "接收端菜单项应勾选");
                Check.False(R.Field<ToolStripMenuItem>(context, "_senderItem").Checked, "发送端菜单项不应勾选");
                Check.Contains("接收端", R.Field<NotifyIcon>(context, "_tray").Text, "托盘文本应更新为接收端");

                // 接收端 → 发送端：立即注销热键、保存模式。
                R.Call(context, "SwitchMode", BridgeModes.Sender);
                Check.Equal(0, RegisteredHotkeys(context).Count, "切到发送端后应注销全部热键");
                Check.Null(R.Field(context, "_activeHotkey"), "切到发送端后 _activeHotkey 应为 null");
                saved = new SettingsStore(BridgePaths.SettingsPath).Load();
                Check.Equal(BridgeModes.Sender, saved.Mode, "切回发送端后 settings.json 应保存 sender");
                Check.True(R.Field<ToolStripMenuItem>(context, "_senderItem").Checked, "发送端菜单项应勾选");
                Check.False(R.Field<ToolStripMenuItem>(context, "_pasteItem").Enabled, "发送端时“粘贴最近接收”应禁用");

                // 再切回接收端：应重新注册。
                R.Call(context, "SwitchMode", BridgeModes.Receiver);
                Check.Equal(1, RegisteredHotkeys(context).Count, "再次切到接收端应重新注册热键");

                // 重复切换到同一模式不产生变化、不崩溃。
                R.Call(context, "SwitchMode", BridgeModes.Receiver);
                Check.Equal(1, RegisteredHotkeys(context).Count, "重复切换到接收端不应重复注册");
                R.Call(context, "SwitchMode", "invalid-mode");
                Check.Equal(1, RegisteredHotkeys(context).Count, "非法模式参数不应改变热键状态");

                context.Dispose();
                Check.Equal(0, RegisteredHotkeys(context).Count, "Dispose 后不应残留已注册热键");
            }
        }

        public static void ApplyingSettingsPersistsInSenderMode()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Sender;
                s.ReceiverHotkey = ReceiverHotkey;
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                Check.Equal(0, RegisteredHotkeys(context).Count, "发送端启动不应注册热键");

                AppSettings candidate = R.Field<AppSettings>(context, "_settings").Clone();
                candidate.AutoPackFiles = false;
                candidate.AutoPackImages = false;
                candidate.ChunkingEnabled = true;
                candidate.ChunkPayloadChars = 12345;
                candidate.ChunkIntervalMs = 300;
                candidate.JpegQuality = 55;
                candidate.MaxImageDimension = 2048;
                candidate.MaxAutoPackMegabytes = 3;
                candidate.ReceiverHotkey = "Ctrl+Alt+Shift+F12";
                candidate.RestoreClipboardAfterPaste = true;
                candidate.AllowExecutablePaste = true;
                candidate.AutoStart = false;

                object result = R.Call(context, "TryApplySettings", candidate);
                Check.Equal(true, (bool)result, "发送端模式下应用设置应成功");

                AppSettings saved = new SettingsStore(BridgePaths.SettingsPath).Load();
                Check.False(saved.AutoPackFiles, "AutoPackFiles 应保存");
                Check.False(saved.AutoPackImages, "AutoPackImages 应保存");
                Check.True(saved.ChunkingEnabled, "ChunkingEnabled 应保存");
                Check.Equal(12345, saved.ChunkPayloadChars, "ChunkPayloadChars 应保存");
                Check.Equal(300, saved.ChunkIntervalMs, "ChunkIntervalMs 应保存");
                Check.Equal(55, saved.JpegQuality, "JpegQuality 应保存");
                Check.Equal(2048, saved.MaxImageDimension, "MaxImageDimension 应保存");
                Check.Equal(3, saved.MaxAutoPackMegabytes, "MaxAutoPackMegabytes 应保存");
                Check.Equal("Ctrl+Alt+Shift+F12", saved.ReceiverHotkey, "发送端模式下应仅保存新热键");
                Check.True(saved.RestoreClipboardAfterPaste, "RestoreClipboardAfterPaste 应保存");
                Check.True(saved.AllowExecutablePaste, "AllowExecutablePaste 应保存");
                Check.Equal(BridgeModes.Sender, saved.Mode, "模式应保持 sender");

                Check.Equal(0, RegisteredHotkeys(context).Count, "发送端模式下不应注册新热键");
                AppSettings live = R.Field<AppSettings>(context, "_settings");
                Check.Equal("Ctrl+Alt+Shift+F12", live.ReceiverHotkey, "内存设置应更新");
                Check.Equal(12345, live.ChunkPayloadChars, "内存设置应更新");
                Check.False(R.Field<ToolStripMenuItem>(context, "_pasteItem").Enabled, "发送端时“粘贴最近接收”应禁用");

                // null 设置被拒绝且不弹模态框（返回 false）。
                object nullResult = R.Call(context, "TryApplySettings", new object[] { null });
                Check.Equal(false, (bool)nullResult, "null 设置应被拒绝");
            }
        }

        // ------------------------------------------------------------------
        // Snipaste PNG-only 上下文级
        // ------------------------------------------------------------------
        public static void ContextPacksPngOnlySnipasteClipboard()
        {
            ResetDataDirectory();
            WriteSettings(s =>
            {
                s.Mode = BridgeModes.Sender;
                s.ChunkingEnabled = false;
                s.AutoPackFiles = true;
                s.AutoPackImages = true;
                s.ImageEncoding = "auto";
            });

            using (var clip = new FakeClipboardPlatform())
            using (var input = new FakeInputPlatform())
            using (var context = new BridgeApplicationContext(false, clip, input))
            {
                using (Bitmap source = Images.Transparent(26, 14))
                {
                    clip.SetExternalPng(Images.ToPng(source), "DeviceIndependentBitmap", "DIB", "DIBV5", "HTML Format", "Snipaste");
                    NotifyClipboardChanged(context);
                    Check.True(Pump.Until(() => clip.WriteCount >= 1, 3000), "PNG-only 剪贴板应触发发送端自动打包");
                    Check.Equal(1, clip.WriteCount, "应只写入一次");
                    EnvelopePart part = EnvelopeTools.ParsePart(clip.TextSnapshot);
                    Check.Equal(TransferKind.Image, part.Kind, "信封类型应为 Image");
                    Check.True(clip.HasImage, "写入后本机剪贴板应有 Bitmap（Snipaste 默认可粘）");
                    using (Bitmap native = clip.ImageSnapshot())
                    {
                        Check.Equal(26, native.Width, "保留的 Bitmap 宽度应一致");
                        Check.Equal(14, native.Height, "保留的 Bitmap 高度应一致");
                        Check.Equal(0, (int)native.GetPixel(25, 0).A, "保留的 Bitmap 应保留透明通道");
                    }
                }

                // Snipaste 常规格式组合（Bitmap + DIB/DIBV5/PNG/HTML/Snipaste）同样应打包。
                using (Bitmap image = Images.Opaque(15, 9))
                {
                    clip.ResetWrites();
                    clip.SetExternalData(SnipasteFixtures.MakeDataObject(image, true, true));
                    NotifyClipboardChanged(context);
                    Check.True(Pump.Until(() => clip.WriteCount >= 1, 3000), "Snipaste 常规格式组合应触发自动打包");
                    Pump.For(150);
                    Check.Equal(1, clip.WriteCount, "应只写入一次");
                    Check.True(clip.HasImage, "写入后本机剪贴板应有 Bitmap");
                    Check.True(EnvelopeCodec.LooksLikeEnvelope(clip.TextSnapshot), "应写入信封");
                }
            }
        }
    }
}
