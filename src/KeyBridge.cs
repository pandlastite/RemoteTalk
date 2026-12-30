using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemoteTalk
{
    public sealed class KeyBridge : IDisposable
    {
        private sealed class DeviceRecord
        {
            public IntPtr Handle;
            public uint DeviceType;
            public string Name;
            public NativeMethods.RID_DEVICE_INFO Info;
            public byte[] PreparsedData;
            public bool PreferIndexedLayout;
            public HashSet<RemoteButton> ActiveButtons = new HashSet<RemoteButton>();
        }

        private sealed class HeldActionState
        {
            public RemoteButton? Button;
            public Hotkey Hotkey;
            public List<int> InjectedModifiers = new List<int>();
            public bool InjectedPrimary;
        }

        private sealed class RawInputMessageWindow : NativeWindow
        {
            private readonly KeyBridge _owner;
            private readonly uint _showMessageId;

            public RawInputMessageWindow(KeyBridge owner, uint showMessageId)
            {
                _owner = owner;
                _showMessageId = showMessageId;
                CreateParams cp = new CreateParams();
                cp.Caption = "RemoteTalk_RawInputWindow";
                cp.Style = 0;
                CreateHandle(cp);
                if (_showMessageId != 0)
                {
                    try
                    {
                        NativeMethods.ChangeWindowMessageFilterEx(Handle, _showMessageId, NativeMethods.MSGFLT_ALLOW, IntPtr.Zero);
                    }
                    catch
                    {
                    }
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == NativeMethods.WM_INPUT)
                {
                    _owner.HandleRawInput(m.LParam);
                }
                else if (m.Msg == NativeMethods.WM_INPUT_DEVICE_CHANGE)
                {
                    _owner.HandleDeviceChange((int)m.WParam, m.LParam);
                }
                else if (_showMessageId != 0 && (uint)m.Msg == _showMessageId)
                {
                    _owner.RaiseShowRequested();
                }
                base.WndProc(ref m);
            }
        }

        private readonly AppConfig _config;
        private readonly Dictionary<RemoteButton, RemoteAction> _actions;
        private readonly Dictionary<IntPtr, DeviceRecord> _devices = new Dictionary<IntPtr, DeviceRecord>();
        private readonly HashSet<RemoteButton> _virtualButtons = new HashSet<RemoteButton>();
        private readonly HashSet<RemoteButton> _bleHidButtons = new HashSet<RemoteButton>();
        private readonly HashSet<RemoteButton> _activeButtons = new HashSet<RemoteButton>();
        private readonly Dictionary<int, long> _suppressedVkUntilTick = new Dictionary<int, long>();
        private readonly HashSet<int> _suppressedActiveVks = new HashSet<int>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private readonly uint _showMessageId;
        private RawInputMessageWindow _messageWindow;
        private IntPtr _keyboardHook = IntPtr.Zero;
        private NativeMethods.LowLevelKeyboardProc _hookProc; // strong reference prevents GC collection

        private bool _mappingEnabled = true;
        private bool _rawInputRegistered = false;
        private bool _etwHidActive = false;
        private bool _rawInputSeenButton = false;
        private bool _isCapturing = false;
        private List<int> _captureHeldModifiers = new List<int>();
        private readonly List<int> _captureChordModifiers = new List<int>();
        private int _captureLastModifier = 0;

        private HeldActionState _heldAction = null;
        private readonly Dictionary<RemoteButton, int> _passthroughHeldVks = new Dictionary<RemoteButton, int>();
        private readonly Timer _passthroughRepeatTimer;
        private RemoteButton? _passthroughRepeatButton = null;
        private readonly Timer _releaseTimer;
        private readonly Timer _captureTimeoutTimer;
        private string _lastHidEvent = "尚未收到 G9N9N 遥控器按键事件";

        public event Action OnStateChanged;
        public event Action OnButtonsChanged;
        public event Action<Hotkey> OnHotkeyCaptured;
        public event Action<string> OnError;
        public event Action OnShowRequested;

        public KeyBridge(AppConfig config, uint showMessageId)
        {
            _config = config ?? new AppConfig();
            _showMessageId = showMessageId;
            _mappingEnabled = _config.MappingEnabled;
            _actions = ConfigStore.DecodeActions(_config);

            _releaseTimer = new Timer();
            _releaseTimer.Tick += delegate
            {
                _releaseTimer.Stop();
                EndHeldAction();
            };

            _passthroughRepeatTimer = new Timer();
            _passthroughRepeatTimer.Tick += delegate
            {
                int repeatVk;
                if (_passthroughRepeatButton.HasValue && _passthroughHeldVks.TryGetValue(_passthroughRepeatButton.Value, out repeatVk))
                {
                    _passthroughRepeatTimer.Interval = 65;
                    List<NativeMethods.INPUT> rep = new List<NativeMethods.INPUT>(1);
                    rep.Add(BuildKeyboardInput(repeatVk, false));
                    SendInputs(rep);
                }
                else
                {
                    _passthroughRepeatTimer.Stop();
                    _passthroughRepeatButton = null;
                }
            };

            _captureTimeoutTimer = new Timer();
            _captureTimeoutTimer.Interval = 15000;
            _captureTimeoutTimer.Tick += delegate
            {
                CancelCapture();
                RaiseError("录入超时，已自动取消。");
            };
        }

        public bool MappingEnabled
        {
            get { return _mappingEnabled; }
            set
            {
                if (_mappingEnabled == value)
                {
                    return;
                }
                _mappingEnabled = value;
                _config.MappingEnabled = value;
                SaveConfig();
                if (!value)
                {
                    ResetAllActions();
                }
                RaiseStateChanged();
            }
        }

        public bool IsRunning
        {
            get { return _rawInputRegistered || _keyboardHook != IntPtr.Zero; }
        }

        public bool RawInputActive
        {
            get { return _rawInputRegistered; }
        }

        public bool EtwHidActive
        {
            get { return _etwHidActive; }
            set
            {
                if (_etwHidActive != value)
                {
                    _etwHidActive = value;
                    RaiseStateChanged();
                }
            }
        }

        public bool KeyboardHookActive
        {
            get { return _keyboardHook != IntPtr.Zero; }
        }

        public bool HidConnected
        {
            get { return _devices.Count > 0; }
        }

        public int ConnectedDeviceCount
        {
            get { return _devices.Count; }
        }

        public bool IsCapturing
        {
            get { return _isCapturing; }
        }

        public string LastHidEvent
        {
            get { return _lastHidEvent; }
        }

        public int ConfiguredMappingCount
        {
            get
            {
                int count = 0;
                foreach (KeyValuePair<RemoteButton, RemoteAction> kv in _actions)
                {
                    if (kv.Value != null && kv.Value.Kind != RemoteActionKind.Passthrough)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public string SelectedButtonId
        {
            get { return _config.SelectedButton; }
            set
            {
                _config.SelectedButton = value;
                SaveConfig();
            }
        }

        public bool HasShownSettings
        {
            get { return _config.HasShownSettings; }
            set
            {
                _config.HasShownSettings = value;
                SaveConfig();
            }
        }

        public bool VoiceMicEnabled
        {
            get { return _config.VoiceMicEnabled; }
            set
            {
                _config.VoiceMicEnabled = value;
                SaveConfig();
            }
        }

        public bool KeepMusicUnmuted
        {
            get { return _config.KeepMusicUnmuted; }
            set
            {
                _config.KeepMusicUnmuted = value;
                SaveConfig();
            }
        }

        public string AudioOutputDeviceName
        {
            get { return _config.AudioOutputDeviceName ?? ""; }
            set
            {
                _config.AudioOutputDeviceName = value ?? "";
                SaveConfig();
            }
        }

        public float VoiceGain
        {
            get { return _config.VoiceGain; }
            set
            {
                _config.VoiceGain = value;
                SaveConfig();
            }
        }

        public void SetVirtualButtonState(RemoteButton button, bool pressed)
        {
            bool changed = pressed ? _virtualButtons.Add(button) : _virtualButtons.Remove(button);
            if (changed)
            {
                _lastHidEvent = string.Format("ATVV 语音键：{0} {1}", RemoteButtonInfo.Get(button).Title, pressed ? "按下" : "松开");
                RefreshGlobalButtons();
            }
        }

        public void SetBleHidButtons(HashSet<RemoteButton> buttons, string eventText)
        {
            _bleHidButtons.Clear();
            if (buttons != null)
            {
                foreach (RemoteButton b in buttons)
                {
                    _bleHidButtons.Add(b);
                }
            }
            if (!string.IsNullOrEmpty(eventText))
            {
                _lastHidEvent = eventText;
            }
            RefreshGlobalButtons();
        }

        public bool IsButtonPressed(RemoteButton button)
        {
            return _activeButtons.Contains(button);
        }

        public RemoteAction GetAction(RemoteButton button)
        {
            RemoteAction action;
            if (_actions.TryGetValue(button, out action) && action != null)
            {
                return action.Clone();
            }
            return new RemoteAction(RemoteActionKind.Passthrough, null);
        }

        public void SetAction(RemoteButton button, RemoteAction action)
        {
            int heldPassVk;
            if (_passthroughHeldVks.TryGetValue(button, out heldPassVk))
            {
                _passthroughHeldVks.Remove(button);
                if (_passthroughRepeatButton.HasValue && _passthroughRepeatButton.Value == button)
                {
                    _passthroughRepeatTimer.Stop();
                    _passthroughRepeatButton = null;
                }
                List<NativeMethods.INPUT> upInputs = new List<NativeMethods.INPUT>(1);
                upInputs.Add(BuildKeyboardInput(heldPassVk, true));
                SendInputs(upInputs);
            }

            if (_heldAction != null && _heldAction.Button.HasValue && _heldAction.Button.Value == button)
            {
                EndHeldAction();
            }
            if (action == null || action.Kind == RemoteActionKind.Passthrough)
            {
                _actions.Remove(button);
            }
            else
            {
                _actions[button] = action.Clone();
            }
            _config.Actions = ConfigStore.EncodeActions(_actions);
            SaveConfig();
            RaiseStateChanged();
        }

        public bool Start()
        {
            Stop();
            try
            {
                _messageWindow = new RawInputMessageWindow(this, _showMessageId);
                RegisterRawInput(_messageWindow.Handle);
                InstallKeyboardHook();
                EnumerateExistingDevices();
                RaiseStateChanged();
                return true;
            }
            catch (Exception ex)
            {
                RaiseError("启动监听失败：" + ex.Message);
                RaiseStateChanged();
                return false;
            }
        }

        public void Stop()
        {
            _captureTimeoutTimer.Stop();
            _releaseTimer.Stop();
            ClearCaptureState();
            ResetAllActions();

            if (_keyboardHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_keyboardHook);
                _keyboardHook = IntPtr.Zero;
            }
            _rawInputRegistered = false;
            _devices.Clear();
            _bleHidButtons.Clear();
            _activeButtons.Clear();

            if (_messageWindow != null)
            {
                try
                {
                    _messageWindow.DestroyHandle();
                }
                catch
                {
                }
                _messageWindow = null;
            }
            RaiseStateChanged();
        }

        public void BeginCapture()
        {
            EndHeldAction();
            ClearCaptureState();
            _isCapturing = true;
            _captureTimeoutTimer.Start();
            RaiseStateChanged();
        }

        public void CancelCapture()
        {
            _captureTimeoutTimer.Stop();
            ClearCaptureState();
            RaiseStateChanged();
        }

        public void TestAction(RemoteButton button)
        {
            EndHeldAction();
            RemoteAction action = GetAction(button);
            if (action.Kind == RemoteActionKind.Passthrough || action.Kind == RemoteActionKind.None)
            {
                return;
            }
            if (action.Kind == RemoteActionKind.HoldShortcut)
            {
                if (action.Hotkey != null && action.Hotkey.IsValid())
                {
                    BeginHold(action.Hotkey, button);
                    _releaseTimer.Interval = 800;
                    _releaseTimer.Start();
                }
            }
            else if (action.Kind == RemoteActionKind.TapShortcut)
            {
                if (action.Hotkey != null && action.Hotkey.IsValid())
                {
                    TapHotkey(action.Hotkey);
                }
            }
            else
            {
                SendMediaKey(action.Kind);
            }
        }

        public void TestHotkey(Hotkey hotkey, int holdMs)
        {
            if (hotkey == null || !hotkey.IsValid())
            {
                return;
            }
            EndHeldAction();
            BeginHold(hotkey, null);
            _releaseTimer.Interval = Math.Max(40, holdMs);
            _releaseTimer.Start();
        }

        public void RefreshDevices()
        {
            EnumerateExistingDevices();
            RaiseStateChanged();
        }

        private void SaveConfig()
        {
            ConfigStore.Save(_config);
        }

        private void RegisterRawInput(IntPtr hwnd)
        {
            uint flags = NativeMethods.RIDEV_INPUTSINK | NativeMethods.RIDEV_DEVNOTIFY;
            NativeMethods.RAWINPUTDEVICE[] devices = new NativeMethods.RAWINPUTDEVICE[]
            {
                new NativeMethods.RAWINPUTDEVICE { usUsagePage = 0x0C, usUsage = 0x01, dwFlags = flags, hwndTarget = hwnd },
                new NativeMethods.RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x06, dwFlags = flags, hwndTarget = hwnd },
                new NativeMethods.RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x80, dwFlags = flags, hwndTarget = hwnd }
            };

            uint size = (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICE));
            _rawInputRegistered = NativeMethods.RegisterRawInputDevices(devices, (uint)devices.Length, size);
            if (!_rawInputRegistered)
            {
                int err = Marshal.GetLastWin32Error();
                RaiseError(string.Format("Raw Input 注册失败（错误码 {0}）。", err));
            }
        }

        private void InstallKeyboardHook()
        {
            _hookProc = new NativeMethods.LowLevelKeyboardProc(KeyboardHookCallback);
            IntPtr hMod = NativeMethods.GetModuleHandle(null);
            _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _hookProc, hMod, 0);
            if (_keyboardHook == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                RaiseError(string.Format("全局键盘钩子安装失败（错误码 {0}）。", err));
            }
        }

        private void EnumerateExistingDevices()
        {
            uint numDevices = 0;
            uint itemSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICELIST));
            uint res = NativeMethods.GetRawInputDeviceList(IntPtr.Zero, ref numDevices, itemSize);
            if (res == unchecked((uint)-1) || numDevices == 0)
            {
                return;
            }

            IntPtr pList = Marshal.AllocHGlobal((int)(numDevices * itemSize));
            try
            {
                uint count = NativeMethods.GetRawInputDeviceList(pList, ref numDevices, itemSize);
                if (count == unchecked((uint)-1))
                {
                    return;
                }

                HashSet<IntPtr> seen = new HashSet<IntPtr>();
                for (uint i = 0; i < count; i++)
                {
                    IntPtr pItem = new IntPtr(pList.ToInt64() + (long)(i * itemSize));
                    NativeMethods.RAWINPUTDEVICELIST item = (NativeMethods.RAWINPUTDEVICELIST)Marshal.PtrToStructure(pItem, typeof(NativeMethods.RAWINPUTDEVICELIST));
                    if (item.dwType != NativeMethods.RIM_TYPEHID && item.dwType != NativeMethods.RIM_TYPEKEYBOARD)
                    {
                        continue;
                    }
                    DeviceRecord rec = TryCreateDeviceRecord(item.hDevice, item.dwType);
                    if (rec != null)
                    {
                        seen.Add(item.hDevice);
                        if (!_devices.ContainsKey(item.hDevice))
                        {
                            _devices[item.hDevice] = rec;
                        }
                    }
                }

                List<IntPtr> toRemove = new List<IntPtr>();
                foreach (IntPtr h in _devices.Keys)
                {
                    if (!seen.Contains(h))
                    {
                        toRemove.Add(h);
                    }
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    RemoveDevice(toRemove[i]);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pList);
            }
        }

        private DeviceRecord TryCreateDeviceRecord(IntPtr hDevice, uint fallbackType)
        {
            if (hDevice == IntPtr.Zero)
            {
                return null;
            }

            string name = GetDeviceName(hDevice);
            NativeMethods.RID_DEVICE_INFO info = new NativeMethods.RID_DEVICE_INFO();
            uint infoSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RID_DEVICE_INFO));
            info.cbSize = infoSize;
            IntPtr pInfo = Marshal.AllocHGlobal((int)infoSize);
            bool hasInfo = false;
            try
            {
                Marshal.StructureToPtr(info, pInfo, false);
                uint got = NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_DEVICEINFO, pInfo, ref infoSize);
                if (got != unchecked((uint)-1))
                {
                    info = (NativeMethods.RID_DEVICE_INFO)Marshal.PtrToStructure(pInfo, typeof(NativeMethods.RID_DEVICE_INFO));
                    hasInfo = true;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pInfo);
            }

            if (hasInfo)
            {
                if (!ChromecastHid.MatchesDeviceInfo(info, name))
                {
                    return null;
                }
            }
            else if (!ChromecastHid.MatchesDeviceName(name))
            {
                return null;
            }

            DeviceRecord rec = new DeviceRecord();
            rec.Handle = hDevice;
            rec.DeviceType = hasInfo ? info.dwType : fallbackType;
            rec.Name = name;
            rec.Info = info;

            if (rec.DeviceType == NativeMethods.RIM_TYPEHID)
            {
                rec.PreparsedData = GetPreparsedData(hDevice);
                rec.PreferIndexedLayout = CheckIndexedLayout(rec.PreparsedData);
            }

            return rec;
        }

        private static string GetDeviceName(IntPtr hDevice)
        {
            uint chars = 0;
            uint res = NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_DEVICENAME, IntPtr.Zero, ref chars);
            if (res == unchecked((uint)-1) || chars == 0 || chars > 4096)
            {
                return "";
            }
            IntPtr buf = Marshal.AllocHGlobal((int)(chars * 2 + 2));
            try
            {
                res = NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_DEVICENAME, buf, ref chars);
                if (res == unchecked((uint)-1))
                {
                    return "";
                }
                return Marshal.PtrToStringUni(buf) ?? "";
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private static byte[] GetPreparsedData(IntPtr hDevice)
        {
            uint size = 0;
            uint res = NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
            if (res == unchecked((uint)-1) || size == 0 || size > 65536)
            {
                return null;
            }
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                res = NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, buf, ref size);
                if (res == unchecked((uint)-1))
                {
                    return null;
                }
                byte[] data = new byte[size];
                Marshal.Copy(buf, data, 0, (int)size);
                return data;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private static bool CheckIndexedLayout(byte[] preparsedData)
        {
            if (preparsedData == null || preparsedData.Length == 0)
            {
                return false;
            }
            GCHandle handle = GCHandle.Alloc(preparsedData, GCHandleType.Pinned);
            try
            {
                NativeMethods.HIDP_CAPS caps;
                if (NativeMethods.HidP_GetCaps(handle.AddrOfPinnedObject(), out caps) == NativeMethods.HIDP_STATUS_SUCCESS)
                {
                    return caps.InputReportByteLength == 3 && caps.UsagePage == 0x0C;
                }
            }
            catch
            {
            }
            finally
            {
                handle.Free();
            }
            return false;
        }

        private void HandleDeviceChange(int code, IntPtr hDevice)
        {
            if (code == NativeMethods.GIDC_ARRIVAL)
            {
                if (!_devices.ContainsKey(hDevice))
                {
                    DeviceRecord rec = TryCreateDeviceRecord(hDevice, NativeMethods.RIM_TYPEHID);
                    if (rec != null)
                    {
                        _devices[hDevice] = rec;
                        _lastHidEvent = "已检测到 G9N9N 遥控器连接";
                        RaiseStateChanged();
                    }
                }
            }
            else if (code == NativeMethods.GIDC_REMOVAL)
            {
                if (RemoveDevice(hDevice))
                {
                    _lastHidEvent = "G9N9N 遥控器已断开连接";
                    RaiseStateChanged();
                }
            }
        }

        private bool RemoveDevice(IntPtr hDevice)
        {
            DeviceRecord rec;
            if (!_devices.TryGetValue(hDevice, out rec))
            {
                return false;
            }
            _devices.Remove(hDevice);
            if (rec.ActiveButtons.Count > 0)
            {
                rec.ActiveButtons.Clear();
                RefreshGlobalButtons();
            }
            return true;
        }

        private void HandleRawInput(IntPtr hRawInput)
        {
            uint size = 0;
            uint headerSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTHEADER));
            uint res = NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, IntPtr.Zero, ref size, headerSize);
            if (res == unchecked((uint)-1) || size < headerSize || size > 65536)
            {
                return;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                res = NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, buffer, ref size, headerSize);
                if (res == unchecked((uint)-1))
                {
                    return;
                }

                NativeMethods.RAWINPUTHEADER header = (NativeMethods.RAWINPUTHEADER)Marshal.PtrToStructure(buffer, typeof(NativeMethods.RAWINPUTHEADER));
                if (header.dwType != NativeMethods.RIM_TYPEHID && header.dwType != NativeMethods.RIM_TYPEKEYBOARD)
                {
                    return;
                }

                DeviceRecord rec;
                if (!_devices.TryGetValue(header.hDevice, out rec))
                {
                    rec = TryCreateDeviceRecord(header.hDevice, header.dwType);
                    if (rec == null)
                    {
                        return;
                    }
                    _devices[header.hDevice] = rec;
                    RaiseStateChanged();
                }

                if (header.dwType == NativeMethods.RIM_TYPEHID)
                {
                    // On x64: RAWINPUTHEADER is 24 bytes, RAWHID header (dwSizeHid + dwCount) is 8 bytes -> bRawData starts at offset 32.
                    if (size < headerSize + 8)
                    {
                        return;
                    }
                    uint dwSizeHid = (uint)Marshal.ReadInt32(buffer, (int)headerSize);
                    uint dwCount = (uint)Marshal.ReadInt32(buffer, (int)headerSize + 4);
                    if (dwSizeHid == 0 || dwCount == 0)
                    {
                        return;
                    }
                    int dataOffset = (int)headerSize + 8;
                    int totalBytes = (int)(dwSizeHid * dwCount);
                    if (dataOffset + totalBytes > (int)size)
                    {
                        return;
                    }

                    byte[] rawAll = new byte[totalBytes];
                    Marshal.Copy(new IntPtr(buffer.ToInt64() + dataOffset), rawAll, 0, totalBytes);

                    for (uint idx = 0; idx < dwCount; idx++)
                    {
                        byte[] report = new byte[dwSizeHid];
                        Buffer.BlockCopy(rawAll, (int)(idx * dwSizeHid), report, 0, (int)dwSizeHid);
                        ProcessHidReport(rec, report);
                    }
                }
                else if (header.dwType == NativeMethods.RIM_TYPEKEYBOARD)
                {
                    // RAWKEYBOARD starts right after RAWINPUTHEADER: MakeCode(2), Flags(2), Reserved(2), VKey(2), Message(4), ExtraInfo(4)
                    if (size < headerSize + 12)
                    {
                        return;
                    }
                    ushort flags = (ushort)Marshal.ReadInt16(buffer, (int)headerSize + 2);
                    ushort vkey = (ushort)Marshal.ReadInt16(buffer, (int)headerSize + 6);
                    bool isUp = (flags & 0x01) != 0; // RI_KEY_BREAK
                    RemoteButton btn;
                    if (ChromecastHid.MapKeyboardVKey(vkey, out btn))
                    {
                        _rawInputSeenButton = true;
                        if (isUp)
                        {
                            rec.ActiveButtons.Remove(btn);
                        }
                        else
                        {
                            rec.ActiveButtons.Add(btn);
                        }
                        _lastHidEvent = string.Format("键盘事件：{0} {1} (VK 0x{2:X2})", RemoteButtonInfo.Get(btn).Title, isUp ? "松开" : "按下", vkey);
                        RefreshGlobalButtons();
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private void ProcessHidReport(DeviceRecord rec, byte[] report)
        {
            List<string> unknown;
            HashSet<RemoteButton> buttons = ChromecastHid.ParseWithPreparsedData(rec.PreparsedData, report, out unknown);
            if (buttons == null)
            {
                buttons = ChromecastHid.ParseRawReportFallback(report, rec.PreferIndexedLayout);
            }
            if (buttons == null)
            {
                _lastHidEvent = string.Format("收到未映射 HID 报告：ID=0x{0:X2}, Len={1}, Data={2}", report[0], report.Length, BitConverter.ToString(report));
                RaiseStateChanged();
                return;
            }

            if (unknown != null && unknown.Count > 0 && buttons.Count == 0)
            {
                _lastHidEvent = "收到未映射 HID Usage：" + string.Join(", ", unknown.ToArray());
            }

            if (buttons.Count > 0)
            {
                _rawInputSeenButton = true;
            }
            rec.ActiveButtons = buttons;
            RefreshGlobalButtons();
        }

        private void RefreshGlobalButtons()
        {
            HashSet<RemoteButton> merged = new HashSet<RemoteButton>();
            foreach (DeviceRecord rec in _devices.Values)
            {
                foreach (RemoteButton b in rec.ActiveButtons)
                {
                    merged.Add(b);
                }
            }
            foreach (RemoteButton vb in _virtualButtons)
            {
                merged.Add(vb);
            }
            foreach (RemoteButton eb in _bleHidButtons)
            {
                merged.Add(eb);
            }

            List<RemoteButton> pressed = new List<RemoteButton>();
            List<RemoteButton> released = new List<RemoteButton>();

            RemoteButtonInfo[] all = RemoteButtonInfo.All;
            for (int i = 0; i < all.Length; i++)
            {
                RemoteButton b = all[i].Button;
                bool nowDown = merged.Contains(b);
                bool wasDown = _activeButtons.Contains(b);
                if (nowDown && !wasDown)
                {
                    pressed.Add(b);
                }
                else if (!nowDown && wasDown)
                {
                    released.Add(b);
                }
            }

            _activeButtons.Clear();
            foreach (RemoteButton b in merged)
            {
                _activeButtons.Add(b);
            }

            for (int i = 0; i < pressed.Count; i++)
            {
                RemoteButtonDown(pressed[i]);
            }
            for (int i = released.Count - 1; i >= 0; i--)
            {
                RemoteButtonUp(released[i]);
            }

            if (pressed.Count > 0 || released.Count > 0)
            {
                RaiseButtonsChanged();
            }
        }

        private void RemoteButtonDown(RemoteButton button)
        {
            RemoteAction action = GetAction(button);
            _lastHidEvent = string.Format("按下：{0} → {1}", RemoteButtonInfo.Get(button).Title, action.Summary());

            if (!_mappingEnabled)
            {
                return;
            }
            if (action.Kind == RemoteActionKind.Passthrough)
            {
                if (_bleHidButtons.Contains(button) && !_rawInputSeenButton)
                {
                    int passVk = ChromecastHid.GetDefaultPassthroughVk(button);
                    if (passVk != 0)
                    {
                        List<NativeMethods.INPUT> passInputs = new List<NativeMethods.INPUT>(1);
                        passInputs.Add(BuildKeyboardInput(passVk, false));
                        SendInputs(passInputs);
                        _passthroughHeldVks[button] = passVk;
                        if (ChromecastHid.IsRepeatablePassthroughButton(button))
                        {
                            _passthroughRepeatButton = button;
                            _passthroughRepeatTimer.Interval = 380;
                            _passthroughRepeatTimer.Start();
                        }
                    }
                }
                return;
            }

            int graceMs;
            int[] suppressVks = ChromecastHid.GetNativeSuppressedVks(button, out graceMs);
            for (int i = 0; i < suppressVks.Length; i++)
            {
                _suppressedActiveVks.Add(suppressVks[i]);
            }

            if (action.Kind == RemoteActionKind.None)
            {
                return;
            }
            if (action.Kind == RemoteActionKind.HoldShortcut)
            {
                if (action.Hotkey != null && action.Hotkey.IsValid() && _heldAction == null)
                {
                    BeginHold(action.Hotkey, button);
                }
            }
            else if (action.Kind == RemoteActionKind.TapShortcut)
            {
                if (action.Hotkey != null && action.Hotkey.IsValid())
                {
                    TapHotkey(action.Hotkey);
                }
            }
            else
            {
                SendMediaKey(action.Kind);
            }
        }

        private void RemoteButtonUp(RemoteButton button)
        {
            RemoteAction action = GetAction(button);
            int graceMs;
            int[] suppressVks = ChromecastHid.GetNativeSuppressedVks(button, out graceMs);
            long now = _clock.ElapsedMilliseconds;
            for (int i = 0; i < suppressVks.Length; i++)
            {
                int vk = suppressVks[i];
                _suppressedActiveVks.Remove(vk);
                if (graceMs > 0 && _mappingEnabled && action.Kind != RemoteActionKind.Passthrough)
                {
                    _suppressedVkUntilTick[vk] = now + graceMs;
                }
            }

            int heldPassVk;
            if (_passthroughHeldVks.TryGetValue(button, out heldPassVk))
            {
                _passthroughHeldVks.Remove(button);
                if (_passthroughRepeatButton.HasValue && _passthroughRepeatButton.Value == button)
                {
                    _passthroughRepeatTimer.Stop();
                    _passthroughRepeatButton = null;
                }
                List<NativeMethods.INPUT> upInputs = new List<NativeMethods.INPUT>(1);
                upInputs.Add(BuildKeyboardInput(heldPassVk, true));
                SendInputs(upInputs);
            }

            if (_heldAction != null && _heldAction.Button.HasValue && _heldAction.Button.Value == button)
            {
                EndHeldAction();
            }
        }

        private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && lParam != IntPtr.Zero)
            {
                NativeMethods.KBDLLHOOKSTRUCT kb = (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));
                if (kb.dwExtraInfo.ToInt64() == NativeMethods.INJECTED_EVENT_MARKER)
                {
                    return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                }

                int msg = wParam.ToInt32();
                bool isDown = (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN);
                bool isUp = (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP);
                int vk = VkNames.NormalizeModifier((int)kb.vkCode, kb.flags);

                if (_isCapturing)
                {
                    HandleCaptureKey(vk, isDown, isUp);
                    return new IntPtr(1);
                }

                if (_mappingEnabled && ShouldSuppressVk(vk))
                {
                    return new IntPtr(1);
                }
            }
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        private bool ShouldSuppressVk(int vk)
        {
            if (_suppressedActiveVks.Contains(vk))
            {
                return true;
            }
            long until;
            if (_suppressedVkUntilTick.TryGetValue(vk, out until))
            {
                if (_clock.ElapsedMilliseconds <= until)
                {
                    return true;
                }
                _suppressedVkUntilTick.Remove(vk);
            }
            return false;
        }

        private void HandleCaptureKey(int vk, bool isDown, bool isUp)
        {
            if (VkNames.IsModifier(vk))
            {
                if (isDown)
                {
                    if (!_captureHeldModifiers.Contains(vk))
                    {
                        _captureHeldModifiers.Add(vk);
                    }
                    if (!_captureChordModifiers.Contains(vk))
                    {
                        _captureChordModifiers.Add(vk);
                    }
                    _captureLastModifier = vk;
                }
                else if (isUp)
                {
                    _captureHeldModifiers.Remove(vk);
                    if (_captureHeldModifiers.Count == 0 && _captureChordModifiers.Count > 0)
                    {
                        int keyCode = _captureChordModifiers[_captureChordModifiers.Count - 1];
                        List<int> mods = _captureChordModifiers.GetRange(0, _captureChordModifiers.Count - 1);
                        FinishCapture(new Hotkey(keyCode, mods));
                    }
                    else if (_captureHeldModifiers.Count == 0 && _captureLastModifier != 0)
                    {
                        FinishCapture(new Hotkey(_captureLastModifier, new int[0]));
                    }
                }
                return;
            }

            if (isDown)
            {
                Hotkey captured = new Hotkey(vk, _captureHeldModifiers);
                FinishCapture(captured);
            }
        }

        private void FinishCapture(Hotkey hotkey)
        {
            _captureTimeoutTimer.Stop();
            ClearCaptureState();
            EndHeldAction();
            Action<Hotkey> handler = OnHotkeyCaptured;
            if (handler != null)
            {
                handler(hotkey);
            }
            RaiseStateChanged();
        }

        private void ClearCaptureState()
        {
            _isCapturing = false;
            _captureHeldModifiers.Clear();
            _captureChordModifiers.Clear();
            _captureLastModifier = 0;
        }

        private void BeginHold(Hotkey hotkey, RemoteButton? button)
        {
            if (_heldAction != null || hotkey == null || !hotkey.IsValid())
            {
                return;
            }

            HeldActionState state = new HeldActionState();
            state.Button = button;
            state.Hotkey = hotkey.Clone();

            List<NativeMethods.INPUT> inputs = new List<NativeMethods.INPUT>();
            if (hotkey.ModifierVks != null)
            {
                for (int i = 0; i < hotkey.ModifierVks.Count; i++)
                {
                    int mvk = hotkey.ModifierVks[i];
                    if (mvk == hotkey.KeyCode)
                    {
                        continue;
                    }
                    if (!IsKeyPhysicallyDown(mvk))
                    {
                        inputs.Add(BuildKeyboardInput(mvk, false));
                        state.InjectedModifiers.Add(mvk);
                    }
                }
            }

            if (!IsKeyPhysicallyDown(hotkey.KeyCode) || !VkNames.IsModifier(hotkey.KeyCode))
            {
                inputs.Add(BuildKeyboardInput(hotkey.KeyCode, false));
                state.InjectedPrimary = true;
            }

            SendInputs(inputs);
            _heldAction = state;
        }

        private void EndHeldAction()
        {
            HeldActionState state = _heldAction;
            if (state == null)
            {
                return;
            }
            _heldAction = null;

            List<NativeMethods.INPUT> inputs = new List<NativeMethods.INPUT>();
            if (state.InjectedPrimary)
            {
                inputs.Add(BuildKeyboardInput(state.Hotkey.KeyCode, true));
            }
            for (int i = state.InjectedModifiers.Count - 1; i >= 0; i--)
            {
                inputs.Add(BuildKeyboardInput(state.InjectedModifiers[i], true));
            }
            SendInputs(inputs);
        }

        private void TapHotkey(Hotkey hotkey)
        {
            EndHeldAction();
            BeginHold(hotkey, null);
            _releaseTimer.Interval = 30;
            _releaseTimer.Start();
        }

        private void SendMediaKey(RemoteActionKind kind)
        {
            int vk = RemoteActionKindHelper.GetMediaVirtualKey(kind);
            if (vk == 0)
            {
                return;
            }
            List<NativeMethods.INPUT> inputs = new List<NativeMethods.INPUT>(2);
            inputs.Add(BuildKeyboardInput(vk, false));
            inputs.Add(BuildKeyboardInput(vk, true));
            SendInputs(inputs);
        }

        private void ResetAllActions()
        {
            _releaseTimer.Stop();
            EndHeldAction();
            ReleaseAllPassthroughKeys();
            _suppressedActiveVks.Clear();
            _suppressedVkUntilTick.Clear();
        }

        private void ReleaseAllPassthroughKeys()
        {
            _passthroughRepeatTimer.Stop();
            _passthroughRepeatButton = null;
            if (_passthroughHeldVks.Count > 0)
            {
                List<NativeMethods.INPUT> ups = new List<NativeMethods.INPUT>();
                foreach (int vk in _passthroughHeldVks.Values)
                {
                    ups.Add(BuildKeyboardInput(vk, true));
                }
                _passthroughHeldVks.Clear();
                SendInputs(ups);
            }
        }

        private static bool IsKeyPhysicallyDown(int vk)
        {
            return (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private static NativeMethods.INPUT BuildKeyboardInput(int vk, bool keyUp)
        {
            NativeMethods.INPUT input = new NativeMethods.INPUT();
            input.type = NativeMethods.INPUT_KEYBOARD;
            input.U.ki.wVk = (ushort)vk;
            input.U.ki.wScan = (ushort)NativeMethods.MapVirtualKey((uint)vk, NativeMethods.MAPVK_VK_TO_VSC);
            uint flags = 0;
            if (ChromecastHid.IsExtendedVk(vk))
            {
                flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
            }
            if (keyUp)
            {
                flags |= NativeMethods.KEYEVENTF_KEYUP;
            }
            input.U.ki.dwFlags = flags;
            input.U.ki.time = 0;
            input.U.ki.dwExtraInfo = new IntPtr(NativeMethods.INJECTED_EVENT_MARKER);
            return input;
        }

        private static void SendInputs(List<NativeMethods.INPUT> inputs)
        {
            if (inputs == null || inputs.Count == 0)
            {
                return;
            }
            NativeMethods.INPUT[] arr = inputs.ToArray();
            int cbSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));
            NativeMethods.SendInput((uint)arr.Length, arr, cbSize);
        }

        private void RaiseStateChanged()
        {
            Action handler = OnStateChanged;
            if (handler != null)
            {
                handler();
            }
        }

        private void RaiseButtonsChanged()
        {
            Action handler = OnButtonsChanged;
            if (handler != null)
            {
                handler();
            }
        }

        private void RaiseError(string message)
        {
            Action<string> handler = OnError;
            if (handler != null)
            {
                handler(message);
            }
        }

        private void RaiseShowRequested()
        {
            Action handler = OnShowRequested;
            if (handler != null)
            {
                handler();
            }
        }

        public void Dispose()
        {
            Stop();
            _passthroughRepeatTimer.Dispose();
            _releaseTimer.Dispose();
            _captureTimeoutTimer.Dispose();
        }
    }
}
