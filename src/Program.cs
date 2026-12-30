using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace RemoteTalk
{
    static class Program
    {
        private static readonly string MutexName = @"Local\RemoteTalk_Windows_SingleInstance";
        private static readonly string ShowMsgName = "WM_REMOTETALK_WINDOWS_SHOW_SETTINGS";

        [STAThread]
        static int Main(string[] args)
        {
            NativeMethods.EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool startMinimized = false;
            bool runSelfTest = false;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase))
                    {
                        runSelfTest = true;
                    }
                    else if (string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                    }
                }
            }

            if (runSelfTest)
            {
                return RunSelfTests();
            }

            uint showMsgId = NativeMethods.RegisterWindowMessage(ShowMsgName);
            bool createdNew;
            using (Mutex mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    if (showMsgId != 0)
                    {
                        NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, showMsgId, IntPtr.Zero, IntPtr.Zero);
                    }
                    return 0;
                }

                RunTrayApp(showMsgId, startMinimized);
            }
            return 0;
        }

        private static void RunTrayApp(uint showMsgId, bool startMinimized)
        {
            string exePath = Application.ExecutablePath;
            AppConfig config = ConfigStore.Load();
            KeyBridge bridge = new KeyBridge(config, showMsgId);
            AtvvVoiceEngine voiceEngine = new AtvvVoiceEngine(config.AudioOutputDeviceName, config.VoiceGain, config.VoiceMicEnabled);
            AudioMuteGuard muteGuard = new AudioMuteGuard(config.KeepMusicUnmuted);
            SettingsForm settingsForm = new SettingsForm(bridge, voiceEngine, muteGuard, exePath);

            voiceEngine.OnVoiceStreamStateChanged += delegate(bool streaming)
            {
                // Snapshot unmuted sessions synchronously BEFORE sending Ctrl+Win to WeType.
                if (streaming)
                {
                    muteGuard.BeginGuard();
                }

                if (settingsForm.IsHandleCreated && !settingsForm.IsDisposed)
                {
                    settingsForm.BeginInvoke(new Action(delegate
                    {
                        bridge.SetVirtualButtonState(RemoteButton.Assistant, streaming);
                    }));
                }

                if (!streaming)
                {
                    muteGuard.EndGuard();
                }
            };

            Icon trayIconImg = EmbeddedResources.LoadIcon("AppIcon.ico");
            NotifyIcon trayIcon = new NotifyIcon();
            trayIcon.Icon = trayIconImg ?? SystemIcons.Application;
            trayIcon.Text = "RemoteTalk — Chromecast G9N9N 按键映射";
            trayIcon.Visible = true;

            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem openItem = new ToolStripMenuItem("打开设置");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += delegate { settingsForm.ShowAndActivate(); };
            menu.Items.Add(openItem);

            ToolStripMenuItem enableItem = new ToolStripMenuItem("启用按键映射");
            enableItem.Checked = bridge.MappingEnabled;
            enableItem.Click += delegate
            {
                bridge.MappingEnabled = !bridge.MappingEnabled;
                enableItem.Checked = bridge.MappingEnabled;
            };
            menu.Items.Add(enableItem);

            menu.Items.Add(new ToolStripSeparator());

            if (!NativeMethods.IsRunAsAdmin())
            {
                ToolStripMenuItem adminItem = new ToolStripMenuItem("以管理员身份重启");
                adminItem.Click += delegate
                {
                    if (NativeMethods.RestartAsAdmin(exePath))
                    {
                        settingsForm.AllowExit();
                        trayIcon.Visible = false;
                        Application.Exit();
                    }
                };
                menu.Items.Add(adminItem);
            }

            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += delegate
            {
                settingsForm.AllowExit();
                trayIcon.Visible = false;
                Application.Exit();
            };
            menu.Items.Add(exitItem);

            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += delegate { settingsForm.ShowAndActivate(); };

            bridge.OnStateChanged += delegate
            {
                if (enableItem.Checked != bridge.MappingEnabled)
                {
                    if (settingsForm.IsHandleCreated)
                    {
                        settingsForm.BeginInvoke(new Action(delegate { enableItem.Checked = bridge.MappingEnabled; }));
                    }
                }
                bool connected = bridge.HidConnected || voiceEngine.IsConnected;
                string statusText = connected
                    ? (bridge.MappingEnabled ? "已连接 · 映射与语音就绪" : "已连接 · 映射已暂停")
                    : "未连接 G9N9N";
                string tip = "RemoteTalk — " + statusText;
                if (tip.Length > 63) tip = tip.Substring(0, 63);
                trayIcon.Text = tip;
            };

            bridge.OnShowRequested += delegate
            {
                settingsForm.ShowAndActivate();
            };

            bridge.Start();
            voiceEngine.Start();

            if (!startMinimized)
            {
                settingsForm.ShowAndActivate();
                bridge.HasShownSettings = true;
            }
            else if (!bridge.HasShownSettings)
            {
                settingsForm.ShowAndActivate();
                bridge.HasShownSettings = true;
            }

            Application.Run();

            trayIcon.Visible = false;
            trayIcon.Dispose();
            muteGuard.Dispose();
            voiceEngine.Dispose();
            bridge.Dispose();
            if (trayIconImg != null)
            {
                trayIconImg.Dispose();
            }
        }

        private static int RunSelfTests()
        {
            List<string> results = new List<string>();
            int failures = 0;

            Action<string, bool, string> check = delegate(string name, bool ok, string detail)
            {
                if (ok)
                {
                    results.Add("[PASS] " + name + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")"));
                }
                else
                {
                    failures++;
                    results.Add("[FAIL] " + name + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")"));
                }
            };

            // 1. Struct sizes on x64
            int inputSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));
            int rawHeaderSize = Marshal.SizeOf(typeof(NativeMethods.RAWINPUTHEADER));
            int devInfoSize = Marshal.SizeOf(typeof(NativeMethods.RID_DEVICE_INFO));
            int usageSize = Marshal.SizeOf(typeof(NativeMethods.USAGE_AND_PAGE));
            check("INPUT struct size == 40 (x64)", inputSize == 40, "actual=" + inputSize);
            check("RAWINPUTHEADER struct size == 24 (x64)", rawHeaderSize == 24, "actual=" + rawHeaderSize);
            check("RID_DEVICE_INFO struct size == 32 (x64)", devInfoSize == 32, "actual=" + devInfoSize);
            check("USAGE_AND_PAGE struct size == 4", usageSize == 4, "actual=" + usageSize);

            // 2. USB & BLE HOGP device path matching
            string usbPath = @"\\?\HID#VID_18D1&PID_9450&MI_01#7&12345678&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
            string blePath = @"\\?\HID#{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&0218d1_PID&9450_REV&0100_aabbccddeeff&Col02#9&112233&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}";
            string otherPath = @"\\?\HID#VID_046D&PID_C52B#7&999999&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
            check("Matches USB G9N9N path", ChromecastHid.MatchesDeviceName(usbPath), "");
            check("Matches BLE HOGP G9N9N path", ChromecastHid.MatchesDeviceName(blePath), "");
            check("Rejects non-G9N9N path", !ChromecastHid.MatchesDeviceName(otherPath), "");

            // 3. Report ID 1 indexed layout parsing
            HashSet<RemoteButton> r1Back = ChromecastHid.ParseRawReportFallback(new byte[] { 0x01, 0x0B, 0x00 }, true);
            HashSet<RemoteButton> r1Up = ChromecastHid.ParseRawReportFallback(new byte[] { 0x01, 0x03, 0x00 }, true);
            HashSet<RemoteButton> r1Empty = ChromecastHid.ParseRawReportFallback(new byte[] { 0x01, 0x00, 0x00 }, true);
            check("Report ID 1 indexed Back (0x0B)", r1Back != null && r1Back.Contains(RemoteButton.Back), "");
            check("Report ID 1 indexed Up (0x03)", r1Up != null && r1Up.Contains(RemoteButton.Up), "");
            check("Report ID 1 empty release", r1Empty != null && r1Empty.Count == 0, "");

            // 4. Report ID 2 16-bit LE consumer usages
            HashSet<RemoteButton> r2Back = ChromecastHid.ParseRawReportFallback(new byte[] { 0x02, 0x24, 0x02 }, false);
            HashSet<RemoteButton> r2VolUp = ChromecastHid.ParseRawReportFallback(new byte[] { 0x02, 0xE9, 0x00 }, false);
            HashSet<RemoteButton> r2Netflix = ChromecastHid.ParseRawReportFallback(new byte[] { 0x02, 0x78, 0x00 }, false);
            check("Report ID 2 Back (0x0224)", r2Back != null && r2Back.Contains(RemoteButton.Back), "");
            check("Report ID 2 VolumeUp (0x00E9)", r2VolUp != null && r2VolUp.Contains(RemoteButton.VolumeUp), "");
            check("Report ID 2 Netflix (0x0078)", r2Netflix != null && r2Netflix.Contains(RemoteButton.Netflix), "");

            // 5. Embedded resources check
            using (Image img = EmbeddedResources.LoadImage("RemoteControl.jpeg"))
            using (Image appImg = EmbeddedResources.LoadImage("AppIcon-preview.png"))
            using (Icon ico = EmbeddedResources.LoadIcon("AppIcon.ico"))
            {
                check("Embedded RemoteControl.jpeg loaded", img != null && img.Width > 0, img != null ? (img.Width + "x" + img.Height) : "null");
                check("Embedded AppIcon-preview.png loaded", appImg != null && appImg.Width > 0, appImg != null ? (appImg.Width + "x" + appImg.Height) : "null");
                check("Embedded AppIcon.ico loaded", ico != null && ico.Width > 0, ico != null ? (ico.Width + "x" + ico.Height) : "null");
            }

            // 6. Config JSON round-trip
            string tmpCfg = Path.Combine(Path.GetTempPath(), "remotetalk_selftest_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                AppConfig src = new AppConfig();
                src.MappingEnabled = false;
                src.SelectedButton = "home";
                Dictionary<RemoteButton, RemoteAction> acts = new Dictionary<RemoteButton, RemoteAction>();
                acts[RemoteButton.Back] = new RemoteAction(RemoteActionKind.HoldShortcut, new Hotkey(0x48, new int[] { 0x5B }));
                acts[RemoteButton.VolumeUp] = new RemoteAction(RemoteActionKind.MediaNext, null);
                src.Actions = ConfigStore.EncodeActions(acts);
                ConfigStore.SaveTo(src, tmpCfg);

                AppConfig loaded = ConfigStore.LoadFrom(tmpCfg);
                Dictionary<RemoteButton, RemoteAction> decoded = ConfigStore.DecodeActions(loaded);
                bool rtOk = !loaded.MappingEnabled
                    && loaded.SelectedButton == "home"
                    && decoded.ContainsKey(RemoteButton.Back)
                    && decoded[RemoteButton.Back].Kind == RemoteActionKind.HoldShortcut
                    && decoded[RemoteButton.Back].Hotkey != null
                    && decoded[RemoteButton.Back].Hotkey.KeyCode == 0x48
                    && decoded[RemoteButton.Back].Hotkey.ModifierVks.Contains(0x5B)
                    && decoded.ContainsKey(RemoteButton.VolumeUp)
                    && decoded[RemoteButton.VolumeUp].Kind == RemoteActionKind.MediaNext;
                check("Config JSON round-trip", rtOk, "");
            }
            finally
            {
                try { if (File.Exists(tmpCfg)) File.Delete(tmpCfg); } catch { }
            }

            // 7. All 16 buttons present with metadata
            check("16 remote buttons defined", RemoteButtonInfo.All.Length == 16, "count=" + RemoteButtonInfo.All.Length);

            // 8. ATVV protocol parsers & IMA-ADPCM decoder
            int capFs;
            bool capOk = AtvvProtocol.TryParseCapsFrameSize(new byte[] { 0x0B, 0x01, 0x00, 0x00, 0x02, 0x00, 0xA0 }, out capFs) && capFs == 160;
            check("ATVV CAPS_RESP frameSize=160", capOk, "actual=" + capFs);

            int syncPred;
            int syncIdx;
            bool syncOk = AtvvProtocol.TryParseAudioSync(new byte[] { 0x0A, 0x00, 0x00, 0x00, 0xFF, 0x80, 0x12 }, out syncPred, out syncIdx)
                && syncPred == -128 && syncIdx == 0x12;
            check("ATVV AUDIO_SYNC parser", syncOk, "pred=" + syncPred + ",idx=" + syncIdx);

            byte sid;
            bool startOk = AtvvProtocol.TryParseAudioStartStreamId(new byte[] { 0x04, 0x00, 0x02, 0x07 }, out sid) && sid == 7;
            check("ATVV AUDIO_START streamId=7", startOk, "sid=" + sid);

            ImaAdpcmDecoder adpcm = new ImaAdpcmDecoder();
            adpcm.HighNibbleFirst = true;
            float[] adpcmDecoded = adpcm.Decode(new byte[] { 0x24, 0x00, 0x91, 0x73 }, 0, 4);
            bool adpcmOk = adpcmDecoded.Length == 8 && adpcmDecoded[0] != 0f;
            check("IMA-ADPCM high-nibble-first decode", adpcmOk, "len=" + adpcmDecoded.Length);

            VoiceDsp dsp = new VoiceDsp();
            dsp.Gain = 4.0f;
            float peak;
            short[] pcm = dsp.ProcessToPcm16(adpcmDecoded, out peak);
            check("VoiceDsp produces PCM16", pcm.Length == 8 && peak > 0f && peak <= 1f, "peak=" + peak.ToString("0.000"));

            // 9. WaveOut struct sizes & virtual cable preference
            int wfxSize = Marshal.SizeOf(typeof(WaveOutSink.WAVEFORMATEX));
            int whdrSize = Marshal.SizeOf(typeof(WaveOutSink.WAVEHDR));
            check("WAVEFORMATEX size == 18", wfxSize == 18, "actual=" + wfxSize);
            check("WAVEHDR size == 48 (x64)", whdrSize == 48, "actual=" + whdrSize);

            List<WaveOutDeviceInfo> fakeDevs = new List<WaveOutDeviceInfo>
            {
                new WaveOutDeviceInfo { DeviceId = 0, Name = "Speakers (Realtek Audio)" },
                new WaveOutDeviceInfo { DeviceId = 1, Name = "CABLE In 16ch (VB-Audio Virtual)" },
                new WaveOutDeviceInfo { DeviceId = 2, Name = "CABLE Input (VB-Audio Virtual C" }
            };
            int prefIdx = WaveOutSink.FindPreferredVirtualCableIndex(fakeDevs);
            check("Prefers CABLE Input over 16ch", prefIdx == 2, "actualIdx=" + prefIdx);

            // 10. Windows WeType SharedData.pb parser & shortcut string parser
            Hotkey hkCw = WeTypeVoiceDetector.ParseShortcutString("Ctrl + Win");
            check("ParseShortcutString Ctrl + Win", hkCw != null && hkCw.ModifierVks.Count == 1 && hkCw.ModifierVks[0] == 0xA2 && hkCw.KeyCode == 0x5B, hkCw != null ? hkCw.DisplayName() : "null");

            Hotkey hkCws = WeTypeVoiceDetector.ParseShortcutString("Ctrl + Win + Shift");
            check("ParseShortcutString Ctrl + Win + Shift", hkCws != null && hkCws.ModifierVks.Count == 2 && hkCws.ModifierVks[0] == 0xA2 && hkCws.ModifierVks[1] == 0x5B && hkCws.KeyCode == 0xA0, hkCws != null ? hkCws.DisplayName() : "null");

            // Exact field-8 submessage bytes: 42 24 08 01 10 00 1A 0A "Ctrl + Win" 22 12 "Ctrl + Win + Shift"
            byte[] fakePb = new byte[]
            {
                0x42, 0x24,
                0x08, 0x01,
                0x10, 0x00,
                0x1A, 0x0A, (byte)'C',(byte)'t',(byte)'r',(byte)'l',(byte)' ',(byte)'+',(byte)' ',(byte)'W',(byte)'i',(byte)'n',
                0x22, 0x12, (byte)'C',(byte)'t',(byte)'r',(byte)'l',(byte)' ',(byte)'+',(byte)' ',(byte)'W',(byte)'i',(byte)'n',(byte)' ',(byte)'+',(byte)' ',(byte)'S',(byte)'h',(byte)'i',(byte)'f',(byte)'t'
            };
            WeTypeVoiceConfiguration pbCfg = WeTypeVoiceDetector.ParseWeTypeSharedDataPb(fakePb);
            bool pbOk = pbCfg != null
                && pbCfg.Mode == WeTypeVoiceMode.PushToTalk
                && pbCfg.Shortcut != null
                && pbCfg.Shortcut.DisplayName() == "左 Ctrl + 左 Win"
                && pbCfg.ToggleShortcut != null
                && pbCfg.ToggleShortcut.DisplayName() == "左 Ctrl + 左 Win + 左 Shift";
            check("WeTypeSharedData.pb parser", pbOk, pbCfg != null ? pbCfg.Message : "null");

            string summary = string.Join(Environment.NewLine, results.ToArray());
            Console.WriteLine(summary);
            Console.WriteLine(failures == 0 ? "ALL PASSED" : ("FAILURES: " + failures));
            return failures == 0 ? 0 : 1;
        }
    }
}
