using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace RemoteTalk
{
    public enum RemoteButton
    {
        Up,
        Down,
        Left,
        Right,
        Ok,
        Back,
        Assistant,
        Home,
        Mute,
        Youtube,
        Netflix,
        Power,
        Minus,
        Cast,
        VolumeUp,
        VolumeDown
    }

    public sealed class RemoteButtonInfo
    {
        public RemoteButton Button;
        public string Id;
        public string Title;
        public float X;
        public float Y;
        public float MarkerSize;
        public float HitTargetSize;
        public bool IsSideButton;
        public bool SupportsHidPreset;
        public string CompatibilityNote;

        private static readonly RemoteButtonInfo[] AllInfos = new RemoteButtonInfo[]
        {
            new RemoteButtonInfo { Button = RemoteButton.Up, Id = "up", Title = "方向上", X = 0.495f, Y = 0.102f, MarkerSize = 24f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Down, Id = "down", Title = "方向下", X = 0.495f, Y = 0.272f, MarkerSize = 24f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Left, Id = "left", Title = "方向左", X = 0.410f, Y = 0.187f, MarkerSize = 24f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Right, Id = "right", Title = "方向右", X = 0.580f, Y = 0.187f, MarkerSize = 24f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Ok, Id = "ok", Title = "OK", X = 0.495f, Y = 0.187f, MarkerSize = 34f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Back, Id = "back", Title = "返回", X = 0.425f, Y = 0.369f, MarkerSize = 34f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Assistant, Id = "assistant", Title = "语音 / 助手", X = 0.566f, Y = 0.371f, MarkerSize = 34f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = "已接入 BLE ATVV 语音协议：按住遥控器语音键即可开启内置麦克风并输出到虚拟声卡，同时自动触发右侧配置的快捷键。" },
            new RemoteButtonInfo { Button = RemoteButton.Home, Id = "home", Title = "Home", X = 0.425f, Y = 0.485f, MarkerSize = 34f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Mute, Id = "mute", Title = "静音", X = 0.566f, Y = 0.487f, MarkerSize = 34f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Youtube, Id = "youtube", Title = "YouTube", X = 0.426f, Y = 0.601f, MarkerSize = 34f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Netflix, Id = "netflix", Title = "NETFLIX", X = 0.567f, Y = 0.602f, MarkerSize = 34f, HitTargetSize = 40f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Power, Id = "power", Title = "电源", X = 0.427f, Y = 0.709f, MarkerSize = 22f, HitTargetSize = 26f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.Minus, Id = "minus", Title = "减号", X = 0.497f, Y = 0.709f, MarkerSize = 18f, HitTargetSize = 26f, IsSideButton = false, SupportsHidPreset = false, CompatibilityNote = "公开 G9N9N HID 预设未包含独立的“−”键事件；如系统能发送它，RemoteTalk 会保留其原生行为。" },
            new RemoteButtonInfo { Button = RemoteButton.Cast, Id = "cast", Title = "输入源 / 投屏", X = 0.566f, Y = 0.710f, MarkerSize = 22f, HitTargetSize = 26f, IsSideButton = false, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.VolumeUp, Id = "volumeUp", Title = "侧边音量 +", X = 0.675f, Y = 0.245f, MarkerSize = 22f, HitTargetSize = 38f, IsSideButton = true, SupportsHidPreset = true, CompatibilityNote = null },
            new RemoteButtonInfo { Button = RemoteButton.VolumeDown, Id = "volumeDown", Title = "侧边音量 −", X = 0.675f, Y = 0.355f, MarkerSize = 22f, HitTargetSize = 38f, IsSideButton = true, SupportsHidPreset = true, CompatibilityNote = null }
        };

        private static readonly Dictionary<RemoteButton, RemoteButtonInfo> ByButton;
        private static readonly Dictionary<string, RemoteButtonInfo> ById;

        static RemoteButtonInfo()
        {
            ByButton = new Dictionary<RemoteButton, RemoteButtonInfo>();
            ById = new Dictionary<string, RemoteButtonInfo>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < AllInfos.Length; i++)
            {
                RemoteButtonInfo info = AllInfos[i];
                ByButton[info.Button] = info;
                ById[info.Id] = info;
            }
        }

        public static RemoteButtonInfo[] All
        {
            get { return AllInfos; }
        }

        public static RemoteButtonInfo Get(RemoteButton button)
        {
            return ByButton[button];
        }

        public static bool TryParseId(string id, out RemoteButton button)
        {
            button = RemoteButton.Back;
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }
            RemoteButtonInfo info;
            if (ById.TryGetValue(id, out info))
            {
                button = info.Button;
                return true;
            }
            RemoteButton parsed;
            if (Enum.TryParse<RemoteButton>(id, true, out parsed))
            {
                button = parsed;
                return true;
            }
            return false;
        }
    }

    public enum RemoteActionKind
    {
        Passthrough,
        None,
        HoldShortcut,
        TapShortcut,
        VolumeUp,
        VolumeDown,
        Mute,
        PlayPause,
        MediaPrevious,
        MediaNext
    }

    public static class RemoteActionKindHelper
    {
        public static readonly RemoteActionKind[] All = new RemoteActionKind[]
        {
            RemoteActionKind.Passthrough,
            RemoteActionKind.None,
            RemoteActionKind.HoldShortcut,
            RemoteActionKind.TapShortcut,
            RemoteActionKind.VolumeUp,
            RemoteActionKind.VolumeDown,
            RemoteActionKind.Mute,
            RemoteActionKind.PlayPause,
            RemoteActionKind.MediaPrevious,
            RemoteActionKind.MediaNext
        };

        public static string GetTitle(RemoteActionKind kind)
        {
            switch (kind)
            {
                case RemoteActionKind.Passthrough: return "保留系统默认";
                case RemoteActionKind.None: return "不执行动作";
                case RemoteActionKind.HoldShortcut: return "按住快捷键";
                case RemoteActionKind.TapShortcut: return "单击快捷键";
                case RemoteActionKind.VolumeUp: return "音量增加";
                case RemoteActionKind.VolumeDown: return "音量减少";
                case RemoteActionKind.Mute: return "静音";
                case RemoteActionKind.PlayPause: return "播放 / 暂停";
                case RemoteActionKind.MediaPrevious: return "上一个";
                case RemoteActionKind.MediaNext: return "下一个";
                default: return kind.ToString();
            }
        }

        public static bool NeedsHotkey(RemoteActionKind kind)
        {
            return kind == RemoteActionKind.HoldShortcut || kind == RemoteActionKind.TapShortcut;
        }

        public static int GetMediaVirtualKey(RemoteActionKind kind)
        {
            switch (kind)
            {
                case RemoteActionKind.VolumeUp: return 0xAF;      // VK_VOLUME_UP
                case RemoteActionKind.VolumeDown: return 0xAE;    // VK_VOLUME_DOWN
                case RemoteActionKind.Mute: return 0xAD;          // VK_VOLUME_MUTE
                case RemoteActionKind.PlayPause: return 0xB3;     // VK_MEDIA_PLAY_PAUSE
                case RemoteActionKind.MediaPrevious: return 0xB1; // VK_MEDIA_PREV_TRACK
                case RemoteActionKind.MediaNext: return 0xB0;     // VK_MEDIA_NEXT_TRACK
                default: return 0;
            }
        }
    }

    public sealed class Hotkey
    {
        public int KeyCode { get; set; }
        public List<int> ModifierVks { get; set; }

        public Hotkey()
        {
            ModifierVks = new List<int>();
        }

        public Hotkey(int keyCode, IEnumerable<int> modifierVks)
        {
            KeyCode = keyCode;
            ModifierVks = new List<int>();
            if (modifierVks != null)
            {
                foreach (int vk in modifierVks)
                {
                    if (!ModifierVks.Contains(vk))
                    {
                        ModifierVks.Add(vk);
                    }
                }
            }
        }

        public Hotkey Clone()
        {
            return new Hotkey(KeyCode, ModifierVks);
        }

        public static Hotkey WinH()
        {
            return new Hotkey(0x48, new int[] { 0x5B }); // LWin + H
        }

        public string DisplayName()
        {
            List<string> parts = new List<string>();
            if (ModifierVks != null)
            {
                for (int i = 0; i < ModifierVks.Count; i++)
                {
                    int mvk = ModifierVks[i];
                    if (mvk == KeyCode)
                    {
                        continue;
                    }
                    parts.Add(VkNames.Get(mvk));
                }
            }
            parts.Add(VkNames.Get(KeyCode));
            return string.Join(" + ", parts.ToArray());
        }

        public bool IsValid()
        {
            return KeyCode > 0 && KeyCode < 256;
        }
    }

    public sealed class RemoteAction
    {
        public RemoteActionKind Kind { get; set; }
        public Hotkey Hotkey { get; set; }

        public RemoteAction()
        {
            Kind = RemoteActionKind.Passthrough;
            Hotkey = null;
        }

        public RemoteAction(RemoteActionKind kind, Hotkey hotkey)
        {
            Kind = kind;
            Hotkey = hotkey != null ? hotkey.Clone() : null;
        }

        public RemoteAction Clone()
        {
            return new RemoteAction(Kind, Hotkey);
        }

        public string Summary()
        {
            if (Kind == RemoteActionKind.HoldShortcut || Kind == RemoteActionKind.TapShortcut)
            {
                string hk = Hotkey != null ? Hotkey.DisplayName() : "未录入";
                return RemoteActionKindHelper.GetTitle(Kind) + " · " + hk;
            }
            return RemoteActionKindHelper.GetTitle(Kind);
        }
    }

    public sealed class AppConfig
    {
        public bool MappingEnabled { get; set; }
        public string SelectedButton { get; set; }
        public bool HasShownSettings { get; set; }
        public bool VoiceMicEnabled { get; set; }
        public bool KeepMusicUnmuted { get; set; }
        public string AudioOutputDeviceName { get; set; }
        public float VoiceGain { get; set; }
        public Dictionary<string, SerializedAction> Actions { get; set; }

        public AppConfig()
        {
            MappingEnabled = true;
            SelectedButton = "assistant";
            HasShownSettings = false;
            VoiceMicEnabled = true;
            KeepMusicUnmuted = true;
            AudioOutputDeviceName = "";
            VoiceGain = 4.0f;
            Actions = new Dictionary<string, SerializedAction>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public sealed class SerializedAction
    {
        public string Kind { get; set; }
        public int KeyCode { get; set; }
        public List<int> ModifierVks { get; set; }

        public SerializedAction()
        {
            Kind = "Passthrough";
            ModifierVks = new List<int>();
        }
    }

    public static class ConfigStore
    {
        private static string GetConfigPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(Path.Combine(appData, "RemoteTalk"), "config.json");
        }

        public static string ConfigFilePath
        {
            get { return GetConfigPath(); }
        }

        public static AppConfig Load()
        {
            return LoadFrom(GetConfigPath());
        }

        public static AppConfig LoadFrom(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return new AppConfig();
                }
                string json = File.ReadAllText(path, Encoding.UTF8);
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                AppConfig cfg = serializer.Deserialize<AppConfig>(json);
                if (cfg == null)
                {
                    return new AppConfig();
                }
                if (cfg.Actions == null)
                {
                    cfg.Actions = new Dictionary<string, SerializedAction>(StringComparer.OrdinalIgnoreCase);
                }
                if (string.IsNullOrEmpty(cfg.SelectedButton))
                {
                    cfg.SelectedButton = "back";
                }
                if (cfg.AudioOutputDeviceName == null)
                {
                    cfg.AudioOutputDeviceName = "";
                }
                if (cfg.VoiceGain < 1.0f || cfg.VoiceGain > 8.0f)
                {
                    cfg.VoiceGain = 4.0f;
                }
                return cfg;
            }
            catch
            {
                return new AppConfig();
            }
        }

        public static void Save(AppConfig cfg)
        {
            SaveTo(cfg, GetConfigPath());
        }

        public static void SaveTo(AppConfig cfg, string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                string json = serializer.Serialize(cfg);
                File.WriteAllText(path, json, Encoding.UTF8);
            }
            catch
            {
            }
        }

        public static Dictionary<RemoteButton, RemoteAction> DecodeActions(AppConfig cfg)
        {
            Dictionary<RemoteButton, RemoteAction> result = new Dictionary<RemoteButton, RemoteAction>();
            if (cfg == null || cfg.Actions == null)
            {
                return result;
            }
            foreach (KeyValuePair<string, SerializedAction> kv in cfg.Actions)
            {
                RemoteButton btn;
                if (!RemoteButtonInfo.TryParseId(kv.Key, out btn) || kv.Value == null)
                {
                    continue;
                }
                RemoteActionKind kind;
                if (!Enum.TryParse<RemoteActionKind>(kv.Value.Kind, true, out kind))
                {
                    continue;
                }
                if (kind == RemoteActionKind.Passthrough)
                {
                    continue;
                }
                Hotkey hk = null;
                if (RemoteActionKindHelper.NeedsHotkey(kind) && kv.Value.KeyCode > 0)
                {
                    hk = new Hotkey(kv.Value.KeyCode, kv.Value.ModifierVks);
                }
                result[btn] = new RemoteAction(kind, hk);
            }
            return result;
        }

        public static Dictionary<string, SerializedAction> EncodeActions(Dictionary<RemoteButton, RemoteAction> actions)
        {
            Dictionary<string, SerializedAction> encoded = new Dictionary<string, SerializedAction>(StringComparer.OrdinalIgnoreCase);
            if (actions == null)
            {
                return encoded;
            }
            foreach (KeyValuePair<RemoteButton, RemoteAction> kv in actions)
            {
                if (kv.Value == null || kv.Value.Kind == RemoteActionKind.Passthrough)
                {
                    continue;
                }
                SerializedAction sa = new SerializedAction();
                sa.Kind = kv.Value.Kind.ToString();
                if (kv.Value.Hotkey != null)
                {
                    sa.KeyCode = kv.Value.Hotkey.KeyCode;
                    sa.ModifierVks = kv.Value.Hotkey.ModifierVks != null
                        ? new List<int>(kv.Value.Hotkey.ModifierVks)
                        : new List<int>();
                }
                encoded[RemoteButtonInfo.Get(kv.Key).Id] = sa;
            }
            return encoded;
        }
    }

    public static class VkNames
    {
        private static readonly Dictionary<int, string> Names;

        static VkNames()
        {
            Names = new Dictionary<int, string>();
            Names[0x08] = "Backspace";
            Names[0x09] = "Tab";
            Names[0x0C] = "Clear";
            Names[0x0D] = "Enter";
            Names[0x10] = "Shift";
            Names[0x11] = "Ctrl";
            Names[0x12] = "Alt";
            Names[0x13] = "Pause";
            Names[0x14] = "Caps Lock";
            Names[0x1B] = "Esc";
            Names[0x20] = "Space";
            Names[0x21] = "Page Up";
            Names[0x22] = "Page Down";
            Names[0x23] = "End";
            Names[0x24] = "Home";
            Names[0x25] = "左方向";
            Names[0x26] = "上方向";
            Names[0x27] = "右方向";
            Names[0x28] = "下方向";
            Names[0x2C] = "Print Screen";
            Names[0x2D] = "Insert";
            Names[0x2E] = "Delete";
            Names[0x5B] = "左 Win";
            Names[0x5C] = "右 Win";
            Names[0x5D] = "Menu";
            Names[0x6A] = "数字键盘 *";
            Names[0x6B] = "数字键盘 +";
            Names[0x6C] = "数字键盘 Enter";
            Names[0x6D] = "数字键盘 -";
            Names[0x6E] = "数字键盘 .";
            Names[0x6F] = "数字键盘 /";
            Names[0x90] = "Num Lock";
            Names[0x91] = "Scroll Lock";
            Names[0xA0] = "左 Shift";
            Names[0xA1] = "右 Shift";
            Names[0xA2] = "左 Ctrl";
            Names[0xA3] = "右 Ctrl";
            Names[0xA4] = "左 Alt";
            Names[0xA5] = "右 Alt";
            Names[0xA6] = "浏览器返回";
            Names[0xA7] = "浏览器前进";
            Names[0xAA] = "浏览器搜索";
            Names[0xAC] = "浏览器主页";
            Names[0xAD] = "静音";
            Names[0xAE] = "音量减少";
            Names[0xAF] = "音量增加";
            Names[0xB0] = "下一首";
            Names[0xB1] = "上一首";
            Names[0xB3] = "播放/暂停";
            Names[0xBA] = ";";
            Names[0xBB] = "=";
            Names[0xBC] = ",";
            Names[0xBD] = "-";
            Names[0xBE] = ".";
            Names[0xBF] = "/";
            Names[0xC0] = "`";
            Names[0xDB] = "[";
            Names[0xDC] = "\\";
            Names[0xDD] = "]";
            Names[0xDE] = "'";

            for (int c = '0'; c <= '9'; c++)
            {
                Names[c] = ((char)c).ToString();
            }
            for (int c = 'A'; c <= 'Z'; c++)
            {
                Names[c] = ((char)c).ToString();
            }
            for (int i = 0; i <= 9; i++)
            {
                Names[0x60 + i] = "数字键盘 " + i.ToString();
            }
            for (int i = 1; i <= 24; i++)
            {
                Names[0x70 + (i - 1)] = "F" + i.ToString();
            }
        }

        public static string Get(int vk)
        {
            string name;
            if (Names.TryGetValue(vk, out name))
            {
                return name;
            }
            return string.Format("按键 0x{0:X2}", vk);
        }

        public static bool IsModifier(int vk)
        {
            return vk == 0x10 || vk == 0x11 || vk == 0x12
                || vk == 0xA0 || vk == 0xA1
                || vk == 0xA2 || vk == 0xA3
                || vk == 0xA4 || vk == 0xA5
                || vk == 0x5B || vk == 0x5C;
        }

        public static int NormalizeModifier(int vk, uint flags)
        {
            // Keep left/right modifier distinction as reported by WH_KEYBOARD_LL.
            if (vk == 0x11)
            {
                return (flags & 0x01) != 0 ? 0xA3 : 0xA2;
            }
            if (vk == 0x12)
            {
                return (flags & 0x01) != 0 ? 0xA5 : 0xA4;
            }
            if (vk == 0x10)
            {
                return 0xA0;
            }
            return vk;
        }
    }

    public static class EmbeddedResources
    {
        public static Stream Open(string name)
        {
            return typeof(EmbeddedResources).Assembly.GetManifestResourceStream(name);
        }

        public static Image LoadImage(string name)
        {
            using (Stream s = Open(name))
            {
                if (s == null)
                {
                    return null;
                }
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    ms.Position = 0;
                    using (Image temp = Image.FromStream(ms))
                    {
                        return new Bitmap(temp);
                    }
                }
            }
        }

        public static Icon LoadIcon(string name)
        {
            using (Stream s = Open(name))
            {
                if (s == null)
                {
                    return null;
                }
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    ms.Position = 0;
                    return new Icon(ms);
                }
            }
        }
    }
}
