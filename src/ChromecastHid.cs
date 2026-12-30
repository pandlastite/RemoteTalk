using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace RemoteTalk
{
    public static class ChromecastHid
    {
        public const uint VendorId = 0x18D1;
        public const uint ProductId = 0x9450;

        private static readonly ushort[] IndexedUsages = new ushort[]
        {
            0x019E, 0x0000, 0x0042, 0x0043, 0x0044, 0x0045,
            0x0041, 0x00E2, 0x0000, 0x0223, 0x0224, 0x00E9,
            0x00EA, 0x0077, 0x0078, 0x0000, 0x0089
        };

        private static readonly Dictionary<ushort, RemoteButton> ConsumerButtons = new Dictionary<ushort, RemoteButton>
        {
            { 0x0042, RemoteButton.Up },
            { 0x0043, RemoteButton.Down },
            { 0x0044, RemoteButton.Left },
            { 0x0045, RemoteButton.Right },
            { 0x0041, RemoteButton.Ok },
            { 0x0224, RemoteButton.Back },
            { 0x0223, RemoteButton.Home },
            { 0x00E9, RemoteButton.VolumeUp },
            { 0x00EA, RemoteButton.VolumeDown },
            { 0x00E2, RemoteButton.Mute },
            { 0x0077, RemoteButton.Youtube },
            { 0x0078, RemoteButton.Netflix },
            { 0x019E, RemoteButton.Power },
            { 0x0089, RemoteButton.Cast },
            { 0x0189, RemoteButton.Cast },
            { 0x0221, RemoteButton.Assistant },
            { 0x0079, RemoteButton.Minus }
        };

        private static readonly Dictionary<ushort, RemoteButton> KeyboardUsageButtons = new Dictionary<ushort, RemoteButton>
        {
            { 0x52, RemoteButton.Up },
            { 0x51, RemoteButton.Down },
            { 0x50, RemoteButton.Left },
            { 0x4F, RemoteButton.Right },
            { 0x28, RemoteButton.Ok },
            { 0x29, RemoteButton.Back },
            { 0x4A, RemoteButton.Home }
        };

        public static bool MatchesDeviceName(string deviceName)
        {
            if (string.IsNullOrEmpty(deviceName))
            {
                return false;
            }
            string lower = deviceName.ToLowerInvariant();
            bool vidMatch = lower.Contains("vid_18d1")
                || lower.Contains("vid&0218d1")
                || lower.Contains("vid&0118d1")
                || lower.Contains("vid&0018d1");
            bool pidMatch = lower.Contains("pid_9450")
                || lower.Contains("pid&9450");
            return vidMatch && pidMatch;
        }

        public static bool MatchesDeviceInfo(NativeMethods.RID_DEVICE_INFO info, string deviceName)
        {
            if (info.dwType == NativeMethods.RIM_TYPEHID)
            {
                if (info.data.hid.dwVendorId == VendorId && info.data.hid.dwProductId == ProductId)
                {
                    return true;
                }
            }
            return MatchesDeviceName(deviceName);
        }

        public static bool MapConsumerUsage(ushort usage, out RemoteButton button)
        {
            return ConsumerButtons.TryGetValue(usage, out button);
        }

        public static bool MapKeyboardUsage(ushort usage, out RemoteButton button)
        {
            return KeyboardUsageButtons.TryGetValue(usage, out button);
        }

        public static bool MapKeyboardVKey(ushort vkey, out RemoteButton button)
        {
            switch (vkey)
            {
                case 0x26: button = RemoteButton.Up; return true;         // VK_UP
                case 0x28: button = RemoteButton.Down; return true;       // VK_DOWN
                case 0x25: button = RemoteButton.Left; return true;       // VK_LEFT
                case 0x27: button = RemoteButton.Right; return true;      // VK_RIGHT
                case 0x0D: button = RemoteButton.Ok; return true;         // VK_RETURN
                case 0x1B: button = RemoteButton.Back; return true;       // VK_ESCAPE
                case 0xA6: button = RemoteButton.Back; return true;       // VK_BROWSER_BACK
                case 0x24: button = RemoteButton.Home; return true;       // VK_HOME
                case 0xAC: button = RemoteButton.Home; return true;       // VK_BROWSER_HOME
                case 0xAA: button = RemoteButton.Assistant; return true;  // VK_BROWSER_SEARCH
                case 0xAD: button = RemoteButton.Mute; return true;       // VK_VOLUME_MUTE
                case 0xAE: button = RemoteButton.VolumeDown; return true; // VK_VOLUME_DOWN
                case 0xAF: button = RemoteButton.VolumeUp; return true;   // VK_VOLUME_UP
                default:
                    button = RemoteButton.Ok;
                    return false;
            }
        }

        public static int[] GetNativeSuppressedVks(RemoteButton button, out int graceMs)
        {
            switch (button)
            {
                case RemoteButton.Up:
                    graceMs = 80;
                    return new int[] { 0x26 };
                case RemoteButton.Down:
                    graceMs = 80;
                    return new int[] { 0x28 };
                case RemoteButton.Left:
                    graceMs = 80;
                    return new int[] { 0x25 };
                case RemoteButton.Right:
                    graceMs = 80;
                    return new int[] { 0x27 };
                case RemoteButton.Ok:
                    graceMs = 80;
                    return new int[] { 0x0D };
                case RemoteButton.Back:
                    graceMs = 150;
                    return new int[] { 0xA6, 0x1B }; // VK_BROWSER_BACK, VK_ESCAPE
                case RemoteButton.Home:
                    graceMs = 150;
                    return new int[] { 0xAC, 0x24 }; // VK_BROWSER_HOME, VK_HOME
                case RemoteButton.Assistant:
                    graceMs = 150;
                    return new int[] { 0xAA };       // VK_BROWSER_SEARCH
                case RemoteButton.Mute:
                    graceMs = 150;
                    return new int[] { 0xAD };       // VK_VOLUME_MUTE
                case RemoteButton.VolumeUp:
                    graceMs = 150;
                    return new int[] { 0xAF };       // VK_VOLUME_UP
                case RemoteButton.VolumeDown:
                    graceMs = 150;
                    return new int[] { 0xAE };       // VK_VOLUME_DOWN
                case RemoteButton.Power:
                    graceMs = 150;
                    return new int[] { 0x5F };       // VK_SLEEP
                default:
                    graceMs = 0;
                    return new int[0];
            }
        }

        public static int GetDefaultPassthroughVk(RemoteButton button)
        {
            switch (button)
            {
                case RemoteButton.Up: return 0x26;         // VK_UP
                case RemoteButton.Down: return 0x28;       // VK_DOWN
                case RemoteButton.Left: return 0x25;       // VK_LEFT
                case RemoteButton.Right: return 0x27;      // VK_RIGHT
                case RemoteButton.Ok: return 0x0D;         // VK_RETURN
                case RemoteButton.Back: return 0x1B;       // VK_ESCAPE
                case RemoteButton.Home: return 0x24;       // VK_HOME
                case RemoteButton.VolumeUp: return 0xAF;   // VK_VOLUME_UP
                case RemoteButton.VolumeDown: return 0xAE; // VK_VOLUME_DOWN
                case RemoteButton.Mute: return 0xAD;       // VK_VOLUME_MUTE
                default: return 0;
            }
        }

        public static bool IsRepeatablePassthroughButton(RemoteButton button)
        {
            switch (button)
            {
                case RemoteButton.Up:
                case RemoteButton.Down:
                case RemoteButton.Left:
                case RemoteButton.Right:
                case RemoteButton.VolumeUp:
                case RemoteButton.VolumeDown:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsExtendedVk(int vk)
        {
            switch (vk)
            {
                case 0x21: // Page Up
                case 0x22: // Page Down
                case 0x23: // End
                case 0x24: // Home
                case 0x25: // Left
                case 0x26: // Up
                case 0x27: // Right
                case 0x28: // Down
                case 0x2C: // PrintScreen
                case 0x2D: // Insert
                case 0x2E: // Delete
                case 0x5B: // LWin
                case 0x5C: // RWin
                case 0x5D: // Apps
                case 0x6F: // Numpad Divide
                case 0x90: // NumLock
                case 0xA3: // RControl
                case 0xA5: // RAlt
                case 0xA6: // Browser Back
                case 0xA7: // Browser Forward
                case 0xAA: // Browser Search
                case 0xAC: // Browser Home
                case 0xAD: // Volume Mute
                case 0xAE: // Volume Down
                case 0xAF: // Volume Up
                case 0xB0: // Media Next
                case 0xB1: // Media Prev
                case 0xB2: // Media Stop
                case 0xB3: // Media Play/Pause
                    return true;
                default:
                    return false;
            }
        }

        public static HashSet<RemoteButton> ParseWithPreparsedData(
            byte[] preparsedData,
            byte[] report,
            out List<string> unknownUsages)
        {
            unknownUsages = new List<string>();
            if (preparsedData == null || preparsedData.Length == 0 || report == null || report.Length == 0)
            {
                return null;
            }

            GCHandle handle = GCHandle.Alloc(preparsedData, GCHandleType.Pinned);
            try
            {
                IntPtr pPreparsed = handle.AddrOfPinnedObject();
                NativeMethods.HIDP_CAPS caps;
                if (NativeMethods.HidP_GetCaps(pPreparsed, out caps) != NativeMethods.HIDP_STATUS_SUCCESS)
                {
                    return null;
                }

                uint usageLength = Math.Max((uint)caps.NumberInputButtonCaps * 4u, 32u);
                NativeMethods.USAGE_AND_PAGE[] list = new NativeMethods.USAGE_AND_PAGE[usageLength];
                int status = NativeMethods.HidP_GetUsagesEx(
                    NativeMethods.HIDP_INPUT,
                    0,
                    list,
                    ref usageLength,
                    pPreparsed,
                    report,
                    (uint)report.Length);

                if (status == NativeMethods.HIDP_STATUS_BUFFER_TOO_SMALL && usageLength > 0)
                {
                    list = new NativeMethods.USAGE_AND_PAGE[usageLength];
                    status = NativeMethods.HidP_GetUsagesEx(
                        NativeMethods.HIDP_INPUT,
                        0,
                        list,
                        ref usageLength,
                        pPreparsed,
                        report,
                        (uint)report.Length);
                }

                if (status != NativeMethods.HIDP_STATUS_SUCCESS)
                {
                    return null;
                }

                HashSet<RemoteButton> buttons = new HashSet<RemoteButton>();
                for (int i = 0; i < usageLength; i++)
                {
                    ushort usagePage = list[i].UsagePage;
                    ushort usage = list[i].Usage;
                    if (usage == 0)
                    {
                        continue;
                    }
                    RemoteButton btn;
                    if (usagePage == 0x0C && MapConsumerUsage(usage, out btn))
                    {
                        buttons.Add(btn);
                    }
                    else if (usagePage == 0x07 && MapKeyboardUsage(usage, out btn))
                    {
                        buttons.Add(btn);
                    }
                    else
                    {
                        unknownUsages.Add(string.Format("0x{0:X2}:0x{1:X4}", usagePage, usage));
                    }
                }
                return buttons;
            }
            catch
            {
                return null;
            }
            finally
            {
                handle.Free();
            }
        }

        // Mirrors macOS ChromecastPreset.buttons fallback for Report ID 1 (indexed) and Report ID 2 (16-bit LE consumer usages).
        public static HashSet<RemoteButton> ParseRawReportFallback(byte[] report, bool preferIndexedLayout)
        {
            if (report == null || report.Length == 0)
            {
                return null;
            }

            byte reportId = report[0];
            if (preferIndexedLayout || reportId == 1)
            {
                if (reportId != 1)
                {
                    return null;
                }
                int start = 1;
                int len = report.Length - start;
                if (len <= 0)
                {
                    return new HashSet<RemoteButton>();
                }
                if (len == 1 && report[start] == 0)
                {
                    return new HashSet<RemoteButton>();
                }
                if (len > 2)
                {
                    len = 2;
                }
                HashSet<RemoteButton> result = new HashSet<RemoteButton>();
                for (int i = 0; i < len; i++)
                {
                    int idx = report[start + i];
                    if (idx == 0)
                    {
                        continue;
                    }
                    if (idx > IndexedUsages.Length)
                    {
                        return null;
                    }
                    ushort usage = IndexedUsages[idx - 1];
                    RemoteButton btn;
                    if (usage != 0 && MapConsumerUsage(usage, out btn))
                    {
                        result.Add(btn);
                    }
                }
                return result;
            }

            if (reportId == 2)
            {
                int payloadLen = report.Length - 1;
                if (payloadLen <= 0 || (payloadLen % 2) != 0)
                {
                    return null;
                }
                HashSet<RemoteButton> result = new HashSet<RemoteButton>();
                for (int offset = 1; offset < report.Length; offset += 2)
                {
                    ushort usage = (ushort)(report[offset] | (report[offset + 1] << 8));
                    RemoteButton btn;
                    if (usage != 0 && MapConsumerUsage(usage, out btn))
                    {
                        result.Add(btn);
                    }
                }
                return result;
            }

            return null;
        }
    }
}
