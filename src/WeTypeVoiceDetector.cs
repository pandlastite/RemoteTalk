using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace RemoteTalk
{
    public enum WeTypeVoiceMode
    {
        Unknown,
        PushToTalk,
        Toggle
    }

    public sealed class WeTypeVoiceConfiguration
    {
        public WeTypeVoiceMode Mode { get; set; }
        public Hotkey Shortcut { get; set; }
        public Hotkey ToggleShortcut { get; set; }
        public string Message { get; set; }
        public string SourcePath { get; set; }

        public WeTypeVoiceConfiguration()
        {
            Mode = WeTypeVoiceMode.Unknown;
            Shortcut = null;
            ToggleShortcut = null;
            Message = "";
            SourcePath = null;
        }

        public string ModeTitle()
        {
            switch (Mode)
            {
                case WeTypeVoiceMode.PushToTalk: return "按住说话";
                case WeTypeVoiceMode.Toggle: return "切换（按一下开始/停止）";
                default: return "未识别";
            }
        }
    }

    public sealed class WeTypeVoiceDetector
    {
        private static readonly HashSet<string> TrackedKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "voicePTTHotKey",
            "voicePTTShortcut_keyCodes",
            "voicePTTShortcut_modifiers",
            "voicePTTShortcut_tapCount",
            "voiceToggleHotKey",
            "voiceToggleShortcut_keyCodes",
            "voiceToggleShortcut_modifiers",
            "voiceToggleShortcut_tapCount",
            "voiceRecorderShortcut_enabled"
        };

        public WeTypeVoiceConfiguration Detect()
        {
            // 1. Primary on Windows WeType 3.x: %USERPROFILE%\AppData\LocalLow\Tencent\WeType\WeTypeSharedData.pb
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string pbPath = Path.Combine(Path.Combine(Path.Combine(Path.Combine(profile, "AppData"), "LocalLow"), "Tencent"), Path.Combine("WeType", "WeTypeSharedData.pb"));
            if (File.Exists(pbPath))
            {
                try
                {
                    byte[] pbBytes = File.ReadAllBytes(pbPath);
                    WeTypeVoiceConfiguration pbCfg = ParseWeTypeSharedDataPb(pbBytes);
                    if (pbCfg != null && (pbCfg.Shortcut != null || pbCfg.ToggleShortcut != null))
                    {
                        pbCfg.SourcePath = pbPath;
                        return pbCfg;
                    }
                }
                catch
                {
                }
            }

            // 2. Fallback: MMKV files (compatible with macOS layout / older versions)
            string[] roots = GetSearchRoots();
            List<string> candidates = new List<string>();

            for (int i = 0; i < roots.Length; i++)
            {
                string root = roots[i];
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    continue;
                }
                CollectCandidateFiles(root, 0, candidates);
            }

            if (candidates.Count == 0)
            {
                WeTypeVoiceConfiguration missing = new WeTypeVoiceConfiguration();
                missing.Message = "未检测到本机微信输入法配置目录（Windows）。可直接使用 Win + H 系统语音听写，或在上方手动录入豆包 / 微信输入法等语音快捷键。";
                return missing;
            }

            candidates.Sort(delegate(string a, string b)
            {
                DateTime ta = File.GetLastWriteTimeUtc(a);
                DateTime tb = File.GetLastWriteTimeUtc(b);
                return tb.CompareTo(ta);
            });

            for (int i = 0; i < candidates.Count; i++)
            {
                string file = candidates[i];
                Dictionary<string, byte[]> values = ParseMmkvFile(file);
                if (values == null || values.Count == 0)
                {
                    continue;
                }
                WeTypeVoiceConfiguration parsed = BuildConfiguration(values, file);
                if (parsed != null)
                {
                    return parsed;
                }
            }

            WeTypeVoiceConfiguration fallback = new WeTypeVoiceConfiguration();
            fallback.Message = "已找到微信输入法目录，但未读取到语音快捷键设置。请先在微信输入法中开启语音输入快捷键，或直接点击“录入”手动绑定 / 使用 Win + H。";
            return fallback;
        }

        public static WeTypeVoiceConfiguration ParseWeTypeSharedDataPb(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return null;
            }

            MmkvReader top = new MmkvReader(data, 0, data.Length);
            while (top.Offset < top.End)
            {
                ulong tag;
                if (!top.ReadVarInt(out tag))
                {
                    break;
                }
                ulong fieldNum = tag >> 3;
                int wireType = (int)(tag & 0x07);

                if (fieldNum == 8 && wireType == 2)
                {
                    ulong subLen;
                    if (!top.ReadVarInt(out subLen) || subLen > (ulong)(top.End - top.Offset))
                    {
                        break;
                    }
                    int subStart = top.Offset;
                    int subEnd = subStart + (int)subLen;
                    WeTypeVoiceConfiguration cfg = ParseVoiceSubMessage(data, subStart, subEnd);
                    if (cfg != null)
                    {
                        return cfg;
                    }
                    top.Offset = subEnd;
                }
                else
                {
                    if (!SkipProtobufField(top, wireType))
                    {
                        break;
                    }
                }
            }
            return null;
        }

        private static WeTypeVoiceConfiguration ParseVoiceSubMessage(byte[] data, int start, int end)
        {
            bool enabled = true;
            long modeVal = 0;
            string pttText = null;
            string toggleText = null;

            MmkvReader sub = new MmkvReader(data, start, end);
            while (sub.Offset < sub.End)
            {
                ulong tag;
                if (!sub.ReadVarInt(out tag))
                {
                    break;
                }
                ulong fieldNum = tag >> 3;
                int wireType = (int)(tag & 0x07);

                if (fieldNum == 1 && wireType == 0)
                {
                    ulong v;
                    if (!sub.ReadVarInt(out v)) break;
                    enabled = (v != 0);
                }
                else if (fieldNum == 2 && wireType == 0)
                {
                    ulong v;
                    if (!sub.ReadVarInt(out v)) break;
                    modeVal = (long)v;
                }
                else if (fieldNum == 3 && wireType == 2)
                {
                    ulong len;
                    if (!sub.ReadVarInt(out len)) break;
                    byte[] sb = sub.ReadBytes((int)len);
                    if (sb == null) break;
                    pttText = Encoding.UTF8.GetString(sb).Trim();
                }
                else if (fieldNum == 4 && wireType == 2)
                {
                    ulong len;
                    if (!sub.ReadVarInt(out len)) break;
                    byte[] sb = sub.ReadBytes((int)len);
                    if (sb == null) break;
                    toggleText = Encoding.UTF8.GetString(sb).Trim();
                }
                else
                {
                    if (!SkipProtobufField(sub, wireType))
                    {
                        break;
                    }
                }
            }

            Hotkey pttHk = ParseShortcutString(pttText);
            Hotkey toggleHk = ParseShortcutString(toggleText);
            if (pttHk == null && toggleHk == null)
            {
                return null;
            }

            WeTypeVoiceConfiguration cfg = new WeTypeVoiceConfiguration();
            cfg.Mode = (modeVal == 1) ? WeTypeVoiceMode.Toggle : WeTypeVoiceMode.PushToTalk;
            cfg.Shortcut = (cfg.Mode == WeTypeVoiceMode.Toggle && toggleHk != null) ? toggleHk : (pttHk ?? toggleHk);
            cfg.ToggleShortcut = toggleHk;

            List<string> msgParts = new List<string>();
            if (pttHk != null)
            {
                msgParts.Add("按住说话：" + pttHk.DisplayName());
            }
            if (toggleHk != null)
            {
                msgParts.Add("免按住：" + toggleHk.DisplayName());
            }
            string prefix = enabled ? "已从微信输入法识别（" : "已从微信输入法识别，但当前未启用（";
            cfg.Message = prefix + string.Join("；", msgParts.ToArray()) + "）。";
            return cfg;
        }

        private static bool SkipProtobufField(MmkvReader reader, int wireType)
        {
            if (wireType == 0)
            {
                ulong dummy;
                return reader.ReadVarInt(out dummy);
            }
            if (wireType == 1)
            {
                return reader.ReadBytes(8) != null;
            }
            if (wireType == 2)
            {
                ulong len;
                if (!reader.ReadVarInt(out len) || len > (ulong)(reader.End - reader.Offset))
                {
                    return false;
                }
                reader.Offset += (int)len;
                return true;
            }
            if (wireType == 5)
            {
                return reader.ReadBytes(4) != null;
            }
            return false;
        }

        public static Hotkey ParseShortcutString(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            string[] tokens = text.Split(new char[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return null;
            }

            List<int> mods = new List<int>();
            int? primary = null;

            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i].Trim();
                int vk;
                if (!TryMapTokenToVk(t, out vk))
                {
                    return null;
                }
                if (VkNames.IsModifier(vk))
                {
                    if (!mods.Contains(vk))
                    {
                        mods.Add(vk);
                    }
                }
                else
                {
                    primary = vk;
                }
            }

            if (primary.HasValue)
            {
                return new Hotkey(primary.Value, mods);
            }
            if (mods.Count > 0)
            {
                int keyCode = mods[mods.Count - 1];
                List<int> leading = mods.GetRange(0, mods.Count - 1);
                return new Hotkey(keyCode, leading);
            }
            return null;
        }

        private static bool TryMapTokenToVk(string token, out int vk)
        {
            vk = 0;
            if (string.IsNullOrEmpty(token))
            {
                return false;
            }
            string lower = token.Trim().ToLowerInvariant();
            switch (lower)
            {
                case "ctrl":
                case "control":
                case "lctrl":
                case "left ctrl":
                case "left control":
                    vk = 0xA2; return true;
                case "rctrl":
                case "right ctrl":
                case "right control":
                    vk = 0xA3; return true;
                case "win":
                case "lwin":
                case "left win":
                case "super":
                case "meta":
                    vk = 0x5B; return true;
                case "rwin":
                case "right win":
                    vk = 0x5C; return true;
                case "alt":
                case "option":
                case "lalt":
                case "left alt":
                    vk = 0xA4; return true;
                case "ralt":
                case "right alt":
                    vk = 0xA5; return true;
                case "shift":
                case "lshift":
                case "left shift":
                    vk = 0xA0; return true;
                case "rshift":
                case "right shift":
                    vk = 0xA1; return true;
                case "space":
                    vk = 0x20; return true;
                case "tab":
                    vk = 0x09; return true;
                case "enter":
                case "return":
                    vk = 0x0D; return true;
                case "esc":
                case "escape":
                    vk = 0x1B; return true;
                case "capslock":
                case "caps lock":
                    vk = 0x14; return true;
            }

            if (lower.Length >= 2 && lower[0] == 'f')
            {
                int fn;
                if (int.TryParse(lower.Substring(1), out fn) && fn >= 1 && fn <= 24)
                {
                    vk = 0x70 + (fn - 1);
                    return true;
                }
            }

            if (lower.Length == 1)
            {
                char ch = char.ToUpperInvariant(lower[0]);
                if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
                {
                    vk = ch;
                    return true;
                }
            }

            return false;
        }

        private static string[] GetSearchRoots()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return new string[]
            {
                Path.Combine(Path.Combine(appData, "Tencent"), "WeType"),
                Path.Combine(Path.Combine(localAppData, "Tencent"), "WeType"),
                Path.Combine(Path.Combine(profile, "Documents"), "WeType"),
                Path.Combine(appData, "WeType"),
                Path.Combine(localAppData, "WeType")
            };
        }

        private static void CollectCandidateFiles(string dir, int depth, List<string> results)
        {
            if (depth > 4)
            {
                return;
            }
            try
            {
                string[] files = Directory.GetFiles(dir);
                for (int i = 0; i < files.Length; i++)
                {
                    string f = files[i];
                    string ext = Path.GetExtension(f);
                    if (string.Equals(ext, ".crc", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".log", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    FileInfo fi = new FileInfo(f);
                    if (fi.Length > 8 && fi.Length < 4 * 1024 * 1024)
                    {
                        string lowerName = fi.Name.ToLowerInvariant();
                        if (lowerName.Contains("mmkv") || lowerName.Contains("setting") || lowerName.Contains("default") || lowerName.Contains("voice") || lowerName.Contains("config") || string.IsNullOrEmpty(ext))
                        {
                            results.Add(f);
                        }
                    }
                }
                string[] subDirs = Directory.GetDirectories(dir);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    CollectCandidateFiles(subDirs[i], depth + 1, results);
                }
            }
            catch
            {
            }
        }

        private static WeTypeVoiceConfiguration BuildConfiguration(Dictionary<string, byte[]> values, string sourcePath)
        {
            byte[] pttCodesRaw;
            if (values.TryGetValue("voicePTTShortcut_keyCodes", out pttCodesRaw))
            {
                string pttStr = DecodeMmkvString(pttCodesRaw);
                byte[] pttModRaw;
                values.TryGetValue("voicePTTShortcut_modifiers", out pttModRaw);
                Hotkey hk = ParseKeyCodesToWindowsHotkey(pttStr, DecodeMmkvInt(pttModRaw));
                if (hk != null)
                {
                    WeTypeVoiceConfiguration cfg = new WeTypeVoiceConfiguration();
                    cfg.Mode = WeTypeVoiceMode.PushToTalk;
                    cfg.Shortcut = hk;
                    cfg.SourcePath = sourcePath;
                    cfg.Message = "已从微信输入法识别到按住说话快捷键：" + hk.DisplayName();
                    return cfg;
                }
            }

            byte[] toggleCodesRaw;
            if (values.TryGetValue("voiceToggleShortcut_keyCodes", out toggleCodesRaw))
            {
                string toggleStr = DecodeMmkvString(toggleCodesRaw);
                byte[] toggleModRaw;
                values.TryGetValue("voiceToggleShortcut_modifiers", out toggleModRaw);
                Hotkey hk = ParseKeyCodesToWindowsHotkey(toggleStr, DecodeMmkvInt(toggleModRaw));
                if (hk != null)
                {
                    WeTypeVoiceConfiguration cfg = new WeTypeVoiceConfiguration();
                    cfg.Mode = WeTypeVoiceMode.Toggle;
                    cfg.Shortcut = hk;
                    cfg.SourcePath = sourcePath;
                    cfg.Message = "已从微信输入法识别到切换语音快捷键：" + hk.DisplayName();
                    return cfg;
                }
            }

            return null;
        }

        private static Hotkey ParseKeyCodesToWindowsHotkey(string text, long? modifiers)
        {
            if (string.IsNullOrEmpty(text) || !text.StartsWith("[") || !text.EndsWith("]"))
            {
                return null;
            }
            string inner = text.Substring(1, text.Length - 2);
            string[] parts = inner.Split(new char[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return null;
            }

            List<int> mods = new List<int>();
            int? primary = null;
            for (int i = 0; i < parts.Length; i++)
            {
                int code;
                if (!int.TryParse(parts[i], out code) || code <= 0 || code > 255)
                {
                    return null;
                }
                if (VkNames.IsModifier(code))
                {
                    if (!mods.Contains(code))
                    {
                        mods.Add(code);
                    }
                }
                else
                {
                    primary = code;
                }
            }

            if (modifiers.HasValue)
            {
                long m = modifiers.Value;
                if ((m & 0x0002) != 0 && !mods.Contains(0xA2) && !mods.Contains(0xA3)) mods.Add(0xA2);
                if ((m & 0x0001) != 0 && !mods.Contains(0xA4) && !mods.Contains(0xA5)) mods.Add(0xA4);
                if ((m & 0x0004) != 0 && !mods.Contains(0xA0) && !mods.Contains(0xA1)) mods.Add(0xA0);
                if ((m & 0x0008) != 0 && !mods.Contains(0x5B) && !mods.Contains(0x5C)) mods.Add(0x5B);
            }

            if (primary.HasValue)
            {
                return new Hotkey(primary.Value, mods);
            }
            if (mods.Count > 0)
            {
                int last = mods[mods.Count - 1];
                return new Hotkey(last, mods);
            }
            return null;
        }

        // Standard MMKV file layout: 4-byte payload length header (LE uint32), followed by varint length + key + varint length + value pairs.
        public static Dictionary<string, byte[]> ParseMmkvFile(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 8)
                {
                    return null;
                }

                uint payloadLen = BitConverter.ToUInt32(bytes, 0);
                if (payloadLen == 0 || payloadLen > (uint)(bytes.Length - 4))
                {
                    return null;
                }

                Dictionary<string, byte[]> values = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                MmkvReader reader = new MmkvReader(bytes, 4, 4 + (int)payloadLen);
                int recordCount = 0;

                // Skip optional initial actualSize varint if present in MMKV format.
                int saved = reader.Offset;
                ulong firstVar;
                if (!reader.ReadVarInt(out firstVar))
                {
                    return null;
                }
                if (firstVar == 0 || firstVar > 128)
                {
                    // Treat as header word (actualSize/sequence) and continue.
                }
                else
                {
                    reader.Offset = saved;
                }

                while (reader.Offset < reader.End)
                {
                    ulong keyLen;
                    if (!reader.ReadVarInt(out keyLen) || keyLen == 0 || keyLen > 512)
                    {
                        break;
                    }
                    byte[] keyBytes = reader.ReadBytes((int)keyLen);
                    if (keyBytes == null)
                    {
                        break;
                    }
                    string key = Encoding.UTF8.GetString(keyBytes);

                    ulong valLen;
                    if (!reader.ReadVarInt(out valLen) || valLen > (ulong)(reader.End - reader.Offset))
                    {
                        break;
                    }
                    byte[] valBytes = reader.ReadBytes((int)valLen);
                    if (valBytes == null)
                    {
                        break;
                    }
                    recordCount++;
                    if (TrackedKeys.Contains(key))
                    {
                        values[key] = valBytes;
                    }
                }

                return recordCount > 0 ? values : null;
            }
            catch
            {
                return null;
            }
        }

        private static string DecodeMmkvString(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return null;
            }
            MmkvReader reader = new MmkvReader(data, 0, data.Length);
            ulong len;
            if (!reader.ReadVarInt(out len) || len > (ulong)(data.Length - reader.Offset))
            {
                return null;
            }
            byte[] strBytes = reader.ReadBytes((int)len);
            if (strBytes == null || reader.Offset != data.Length)
            {
                return null;
            }
            return Encoding.UTF8.GetString(strBytes);
        }

        private static long? DecodeMmkvInt(byte[] data)
        {
            if (data == null)
            {
                return null;
            }
            if (data.Length == 4)
            {
                return BitConverter.ToInt32(data, 0);
            }
            if (data.Length == 8)
            {
                return BitConverter.ToInt64(data, 0);
            }
            return null;
        }

        private sealed class MmkvReader
        {
            public readonly byte[] Bytes;
            public int Offset;
            public readonly int End;

            public MmkvReader(byte[] bytes, int offset, int end)
            {
                Bytes = bytes;
                Offset = offset;
                End = end;
            }

            public bool ReadVarInt(out ulong value)
            {
                value = 0;
                int shift = 0;
                while (Offset < End && shift < 70)
                {
                    byte b = Bytes[Offset];
                    Offset++;
                    value |= ((ulong)(b & 0x7F)) << shift;
                    if ((b & 0x80) == 0)
                    {
                        return true;
                    }
                    shift += 7;
                }
                return false;
            }

            public byte[] ReadBytes(int count)
            {
                if (count < 0 || count > (End - Offset))
                {
                    return null;
                }
                byte[] copy = new byte[count];
                Buffer.BlockCopy(Bytes, Offset, copy, 0, count);
                Offset += count;
                return copy;
            }
        }
    }
}
