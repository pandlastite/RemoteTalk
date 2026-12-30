using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace RemoteTalk
{
    public sealed class BthPortAttParser
    {
        private const int MaxL2capBytes = 4096;
        private const int MaxFragments = 32;

        private sealed class FragmentState
        {
            public List<byte> Buffer;
            public long StartedMs;
        }

        private static readonly Dictionary<byte, RemoteButton> DirectReportButtons = new Dictionary<byte, RemoteButton>
        {
            { 0x01, RemoteButton.Power },
            { 0x03, RemoteButton.Up },
            { 0x04, RemoteButton.Down },
            { 0x05, RemoteButton.Left },
            { 0x06, RemoteButton.Right },
            { 0x07, RemoteButton.Ok },
            { 0x08, RemoteButton.Mute },
            { 0x0A, RemoteButton.Home },
            { 0x0B, RemoteButton.Back },
            { 0x0C, RemoteButton.VolumeUp },
            { 0x0D, RemoteButton.VolumeDown },
            { 0x0E, RemoteButton.Youtube },
            { 0x0F, RemoteButton.Netflix },
            { 0x11, RemoteButton.Cast }
        };

        private readonly object _lock = new object();
        private readonly Dictionary<long, FragmentState> _fragments = new Dictionary<long, FragmentState>();
        private readonly HashSet<ushort> _ignoredAttrHandles = new HashSet<ushort>();
        private readonly HashSet<RemoteButton> _lastButtons = new HashSet<RemoteButton>();
        private byte[] _expectedProbeRequest;
        private int _targetAclHandle = -1;
        private bool _truncatedReported = false;
        private int _decodedLogCount = 0;

        public event Action<ushort> OnAclHandleLocked;
        public event Action<HashSet<RemoteButton>, ushort, byte[]> OnButtonsUpdated;
        public event Action<ushort, int, int> OnTruncatedNotification;
        public event Action<string> OnLog;

        public int TargetAclHandle
        {
            get { lock (_lock) { return _targetAclHandle; } }
        }

        public static byte[] BuildProbeRequest(Guid marker)
        {
            byte[] g = marker.ToByteArray();
            byte[] req = new byte[23];
            req[0] = 0x06; // ATT Find By Type Value Request
            req[1] = 0x01; // Start Handle 0x0001 LE
            req[2] = 0x00;
            req[3] = 0xFF; // End Handle 0xFFFF LE
            req[4] = 0xFF;
            req[5] = 0x00; // Primary Service UUID 0x2800 LE
            req[6] = 0x28;
            // Reversed RFC 4122 bytes (matches BLE wire order for little-endian 128-bit UUID)
            req[7] = g[15];
            req[8] = g[14];
            req[9] = g[13];
            req[10] = g[12];
            req[11] = g[11];
            req[12] = g[10];
            req[13] = g[9];
            req[14] = g[8];
            req[15] = g[6];
            req[16] = g[7];
            req[17] = g[4];
            req[18] = g[5];
            req[19] = g[0];
            req[20] = g[1];
            req[21] = g[2];
            req[22] = g[3];
            return req;
        }

        public void SetProbeMarker(Guid marker)
        {
            lock (_lock)
            {
                _expectedProbeRequest = BuildProbeRequest(marker);
                _targetAclHandle = -1;
                _truncatedReported = false;
                _decodedLogCount = 0;
                _fragments.Clear();
            }
        }

        public void SetIgnoredAttrHandles(IEnumerable<ushort> handles)
        {
            lock (_lock)
            {
                _ignoredAttrHandles.Clear();
                if (handles != null)
                {
                    foreach (ushort h in handles)
                    {
                        if (h != 0)
                        {
                            _ignoredAttrHandles.Add(h);
                        }
                    }
                }
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _fragments.Clear();
                _targetAclHandle = -1;
                _lastButtons.Clear();
                _truncatedReported = false;
            }
        }

        public static bool TryDecodeBleHidReport(byte[] value, out HashSet<RemoteButton> buttons)
        {
            buttons = null;
            if (value == null || value.Length == 0)
            {
                return false;
            }

            if (value.Length == 3 && (value[0] == 0x01 || value[0] == 0x02))
            {
                byte[] stripped = new byte[2];
                stripped[0] = value[1];
                stripped[1] = value[2];
                return TryDecodeBleHidReport(stripped, out buttons);
            }

            if (value.Length == 8)
            {
                for (int i = 1; i < 8; i++)
                {
                    if (value[i] != 0)
                    {
                        return false;
                    }
                }
                if (value[0] == 0)
                {
                    buttons = new HashSet<RemoteButton>();
                    return true;
                }
                RemoteButton btn8;
                if (DirectReportButtons.TryGetValue(value[0], out btn8))
                {
                    buttons = new HashSet<RemoteButton>();
                    buttons.Add(btn8);
                    return true;
                }
                return false;
            }

            if (value.Length == 2)
            {
                ushort usage = (ushort)(value[0] | (value[1] << 8));
                if (usage == 0)
                {
                    buttons = new HashSet<RemoteButton>();
                    return true;
                }
                RemoteButton btnC;
                if (ChromecastHid.MapConsumerUsage(usage, out btnC))
                {
                    buttons = new HashSet<RemoteButton>();
                    buttons.Add(btnC);
                    return true;
                }
                if (value[1] == 0)
                {
                    RemoteButton btnD;
                    if (DirectReportButtons.TryGetValue(value[0], out btnD))
                    {
                        buttons = new HashSet<RemoteButton>();
                        buttons.Add(btnD);
                        return true;
                    }
                }
                return false;
            }

            if (value.Length == 1)
            {
                if (value[0] == 0)
                {
                    buttons = new HashSet<RemoteButton>();
                    return true;
                }
                RemoteButton btn1;
                if (DirectReportButtons.TryGetValue(value[0], out btn1))
                {
                    buttons = new HashSet<RemoteButton>();
                    buttons.Add(btn1);
                    return true;
                }
                return false;
            }

            return false;
        }

        public void FeedPacket(byte bipType, byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return;
            }

            if (bipType == 2) // HCI Event
            {
                HandleHciEvent(data);
                return;
            }

            if (bipType != 3 && bipType != 4)
            {
                return;
            }

            if (data.Length < 4)
            {
                return;
            }

            ushort flags = (ushort)(data[0] | (data[1] << 8));
            int aclHandle = flags & 0x0FFF;
            int boundary = (flags >> 12) & 0x03;
            int declaredLen = data[2] | (data[3] << 8);
            int actualLen = data.Length - 4;
            long fragKey = ((long)bipType << 16) | (uint)aclHandle;

            if (actualLen < declaredLen)
            {
                bool shouldReportTruncated = false;
                ushort truncAttr = 0;
                lock (_lock)
                {
                    _fragments.Remove(fragKey);
                    if (bipType == 3 && _targetAclHandle == aclHandle && data.Length >= 11)
                    {
                        ushort cid = (ushort)(data[6] | (data[7] << 8));
                        byte attOp = data[8];
                        if (cid == 4 && (attOp == 0x1B || attOp == 0x1D))
                        {
                            truncAttr = (ushort)(data[9] | (data[10] << 8));
                            if (!_ignoredAttrHandles.Contains(truncAttr) && !_truncatedReported)
                            {
                                _truncatedReported = true;
                                shouldReportTruncated = true;
                            }
                        }
                    }
                }
                if (shouldReportTruncated)
                {
                    RaiseLog(string.Format("BthPort ETW 收到被截断的 BLE 通知：attr=0x{0:X4}, declared={1}, actual={2}（可能需要开关一次蓝牙或重启以生效 EtwLogSensitiveData）", truncAttr, declaredLen, actualLen));
                    Action<ushort, int, int> truncHandler = OnTruncatedNotification;
                    if (truncHandler != null)
                    {
                        truncHandler(truncAttr, declaredLen, actualLen);
                    }
                }
                return;
            }

            if (declaredLen <= 0)
            {
                return;
            }

            byte[] payload = new byte[declaredLen];
            Buffer.BlockCopy(data, 4, payload, 0, declaredLen);

            byte[] l2capPdu = null;
            lock (_lock)
            {
                long nowMs = Environment.TickCount & 0x7FFFFFFF;
                if (boundary == 1)
                {
                    FragmentState prior;
                    if (!_fragments.TryGetValue(fragKey, out prior))
                    {
                        return;
                    }
                    _fragments.Remove(fragKey);
                    if (Math.Abs(nowMs - prior.StartedMs) > 2000 || prior.Buffer.Count + payload.Length > MaxL2capBytes + 4)
                    {
                        return;
                    }
                    prior.Buffer.AddRange(payload);
                    l2capPdu = prior.Buffer.ToArray();
                }
                else if (boundary == 0 || boundary == 2)
                {
                    _fragments.Remove(fragKey);
                    l2capPdu = payload;
                }
                else
                {
                    return;
                }

                if (l2capPdu.Length < 4)
                {
                    return;
                }

                int l2capLen = l2capPdu[0] | (l2capPdu[1] << 8);
                int cid = l2capPdu[2] | (l2capPdu[3] << 8);
                if (l2capLen > MaxL2capBytes || l2capPdu.Length > l2capLen + 4)
                {
                    return;
                }
                if (l2capPdu.Length < l2capLen + 4)
                {
                    if (_fragments.Count >= MaxFragments)
                    {
                        _fragments.Clear();
                    }
                    FragmentState st = new FragmentState();
                    st.StartedMs = nowMs;
                    st.Buffer = new List<byte>(l2capPdu);
                    _fragments[fragKey] = st;
                    return;
                }
                if (cid != 4)
                {
                    return;
                }
            }

            int attLen = l2capPdu.Length - 4;
            if (attLen <= 0)
            {
                return;
            }
            byte[] att = new byte[attLen];
            Buffer.BlockCopy(l2capPdu, 4, att, 0, attLen);

            if (bipType == 4) // ACL TX
            {
                bool locked = false;
                lock (_lock)
                {
                    if (_expectedProbeRequest != null && BytesEqual(att, _expectedProbeRequest))
                    {
                        _targetAclHandle = aclHandle;
                        _truncatedReported = false;
                        locked = true;
                    }
                }
                if (locked)
                {
                    RaiseLog(string.Format("BthPort ETW 已锁定 G9N9N ACL 句柄: 0x{0:X4}", aclHandle));
                    Action<ushort> lockHandler = OnAclHandleLocked;
                    if (lockHandler != null)
                    {
                        lockHandler((ushort)aclHandle);
                    }
                }
            }
            else if (bipType == 3 && att.Length >= 3 && (att[0] == 0x1B || att[0] == 0x1D))
            {
                ushort attrHandle = (ushort)(att[1] | (att[2] << 8));
                byte[] value = new byte[att.Length - 3];
                Buffer.BlockCopy(att, 3, value, 0, value.Length);

                lock (_lock)
                {
                    if (_targetAclHandle != aclHandle || _ignoredAttrHandles.Contains(attrHandle))
                    {
                        return;
                    }
                }

                HashSet<RemoteButton> buttons;
                if (!TryDecodeBleHidReport(value, out buttons))
                {
                    return;
                }

                bool changed = false;
                bool shouldLog = false;
                lock (_lock)
                {
                    if (!_lastButtons.SetEquals(buttons))
                    {
                        _lastButtons.Clear();
                        foreach (RemoteButton b in buttons)
                        {
                            _lastButtons.Add(b);
                        }
                        changed = true;
                    }
                    if (changed && _decodedLogCount < 8)
                    {
                        _decodedLogCount++;
                        shouldLog = true;
                    }
                }

                if (shouldLog)
                {
                    RaiseLog(string.Format("BthPort ETW 收到按键通知：attr=0x{0:X4}, len={1}, data={2}", attrHandle, value.Length, BitConverter.ToString(value)));
                }
                if (changed)
                {
                    Action<HashSet<RemoteButton>, ushort, byte[]> btnHandler = OnButtonsUpdated;
                    if (btnHandler != null)
                    {
                        btnHandler(new HashSet<RemoteButton>(buttons), attrHandle, value);
                    }
                }
            }
        }

        private void HandleHciEvent(byte[] data)
        {
            if (data.Length >= 6 && data[0] == 0x05 && data[2] == 0x00)
            {
                int discHandle = data[3] | (data[4] << 8);
                bool released = false;
                lock (_lock)
                {
                    if (_targetAclHandle == discHandle)
                    {
                        _targetAclHandle = -1;
                        _fragments.Clear();
                        if (_lastButtons.Count > 0)
                        {
                            _lastButtons.Clear();
                            released = true;
                        }
                    }
                }
                if (released)
                {
                    Action<HashSet<RemoteButton>, ushort, byte[]> btnHandler = OnButtonsUpdated;
                    if (btnHandler != null)
                    {
                        btnHandler(new HashSet<RemoteButton>(), 0, new byte[0]);
                    }
                }
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }
            return true;
        }

        private void RaiseLog(string message)
        {
            Action<string> handler = OnLog;
            if (handler != null)
            {
                handler(message);
            }
        }
    }

    public sealed class BthPortEtwCapture : IDisposable
    {
        private const string SessionName = "RemoteTalk-BthPort-Capture";
        private const string BthPortParamsKey = @"SYSTEM\CurrentControlSet\Services\BthPort\Parameters";
        private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
        private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
        private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
        private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
        private const uint EVENT_TRACE_CONTROL_STOP = 1;
        private const uint EVENT_TRACE_CONTROL_FLUSH = 3;
        private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
        private const uint ERROR_SUCCESS = 0;
        private const uint ERROR_ALREADY_EXISTS = 183;
        private const uint ERROR_CANCELLED = 1223;
        private const uint ERROR_CTX_CLOSE_PENDING = 7007;
        private const ulong INVALID_PROCESSTRACE_HANDLE = 0xFFFFFFFFFFFFFFFFUL;
        private const ushort BthPortPacketEventId = 402;
        private const int PropertiesAllocSize = 120 + 1024;
        private const int NameOffset = 120;

        private static readonly Guid BthPortProviderGuid = new Guid("8a1f9517-3a8c-4a9e-a018-4f17a200f277");
        private static readonly Guid SessionGuid = new Guid("7b9c2b81-51a4-4f42-b1c9-4e6731f58a10");

        private delegate void EventRecordCallbackDelegate(IntPtr eventRecord);

        [StructLayout(LayoutKind.Sequential)]
        public struct WNODE_HEADER
        {
            public uint BufferSize;
            public uint ProviderId;
            public ulong HistoricalContext;
            public long TimeStamp;
            public Guid Guid;
            public uint ClientContext;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct EVENT_TRACE_PROPERTIES
        {
            public WNODE_HEADER Wnode;
            public uint BufferSize;
            public uint MinimumBuffers;
            public uint MaximumBuffers;
            public uint MaximumFileSize;
            public uint LogFileMode;
            public uint FlushTimer;
            public uint EnableFlags;
            public int AgeLimit;
            public uint NumberOfBuffers;
            public uint FreeBuffers;
            public uint EventsLost;
            public uint BuffersWritten;
            public uint LogBuffersLost;
            public uint RealTimeBuffersLost;
            public IntPtr LoggerThreadId;
            public uint LogFileNameOffset;
            public uint LoggerNameOffset;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct EVENT_HEADER
        {
            public ushort Size;
            public ushort HeaderType;
            public ushort Flags;
            public ushort EventProperty;
            public uint ThreadId;
            public uint ProcessId;
            public long TimeStamp;
            public Guid ProviderId;
            public ushort Id;
            public byte Version;
            public byte Channel;
            public byte Level;
            public byte Opcode;
            public ushort Task;
            public ulong Keyword;
            public ulong ProcessorTime;
            public Guid ActivityId;
        }

        [StructLayout(LayoutKind.Explicit, Size = 112)]
        public struct EVENT_RECORD
        {
            [FieldOffset(0)]
            public EVENT_HEADER EventHeader;
            [FieldOffset(80)]
            public uint BufferContext;
            [FieldOffset(84)]
            public ushort ExtendedDataCount;
            [FieldOffset(86)]
            public ushort UserDataLength;
            [FieldOffset(88)]
            public IntPtr ExtendedData;
            [FieldOffset(96)]
            public IntPtr UserData;
            [FieldOffset(104)]
            public IntPtr UserContext;
        }

        [StructLayout(LayoutKind.Explicit, Size = 448)]
        public struct EVENT_TRACE_LOGFILEW
        {
            [FieldOffset(0)]
            public IntPtr LogFileName;
            [FieldOffset(8)]
            public IntPtr LoggerName;
            [FieldOffset(16)]
            public long CurrentTime;
            [FieldOffset(24)]
            public uint BuffersRead;
            [FieldOffset(28)]
            public uint ProcessTraceMode;
            [FieldOffset(400)]
            public IntPtr BufferCallback;
            [FieldOffset(408)]
            public uint BufferSize;
            [FieldOffset(412)]
            public uint Filled;
            [FieldOffset(416)]
            public uint EventsLost;
            [FieldOffset(424)]
            public IntPtr EventRecordCallback;
            [FieldOffset(432)]
            public uint IsKernelTrace;
            [FieldOffset(440)]
            public IntPtr Context;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPERTY_DATA_DESCRIPTOR
        {
            public ulong PropertyName;
            public uint ArrayIndex;
            public uint Reserved;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint StartTraceW(out ulong sessionHandle, string instanceName, IntPtr properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ControlTraceW(ulong sessionHandle, string instanceName, IntPtr properties, uint controlCode);

        [DllImport("advapi32.dll")]
        private static extern uint EnableTraceEx2(
            ulong traceHandle,
            ref Guid providerId,
            uint controlCode,
            byte level,
            ulong matchAnyKeyword,
            ulong matchAllKeyword,
            uint timeout,
            IntPtr enableParameters);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

        [DllImport("advapi32.dll")]
        private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

        [DllImport("advapi32.dll")]
        private static extern uint CloseTrace(ulong traceHandle);

        [DllImport("tdh.dll")]
        private static extern uint TdhGetPropertySize(
            IntPtr pEvent,
            uint tdhContextCount,
            IntPtr pTdhContext,
            uint propertyDataCount,
            ref PROPERTY_DATA_DESCRIPTOR pPropertyData,
            out uint pPropertySize);

        [DllImport("tdh.dll")]
        private static extern uint TdhGetProperty(
            IntPtr pEvent,
            uint tdhContextCount,
            IntPtr pTdhContext,
            uint propertyDataCount,
            ref PROPERTY_DATA_DESCRIPTOR pPropertyData,
            uint bufferSize,
            byte[] pBuffer);

        private readonly object _ctlLock = new object();
        private readonly Action<string> _log;
        private readonly BthPortAttParser _parser = new BthPortAttParser();
        private EventRecordCallbackDelegate _callbackPin;
        private IntPtr _propsBuf = IntPtr.Zero;
        private IntPtr _flushPropsBuf = IntPtr.Zero;
        private IntPtr _sessionNamePtr = IntPtr.Zero;
        private IntPtr _propTypeNamePtr = IntPtr.Zero;
        private IntPtr _propDataNamePtr = IntPtr.Zero;
        private IntPtr _propDataLenNamePtr = IntPtr.Zero;
        private ulong _sessionHandle = 0;
        private ulong _traceHandle = INVALID_PROCESSTRACE_HANDLE;
        private Thread _workerThread = null;
        private System.Threading.Timer _flushTimer = null;
        private bool _active = false;
        private bool _disposed = false;

        public event Action<HashSet<RemoteButton>, ushort, byte[]> OnButtonsUpdated
        {
            add { _parser.OnButtonsUpdated += value; }
            remove { _parser.OnButtonsUpdated -= value; }
        }

        public event Action<ushort> OnAclHandleLocked
        {
            add { _parser.OnAclHandleLocked += value; }
            remove { _parser.OnAclHandleLocked -= value; }
        }

        public BthPortEtwCapture(Action<string> log)
        {
            _log = log;
            _parser.OnLog += Log;
        }

        public bool IsActive
        {
            get { lock (_ctlLock) { return _active; } }
        }

        public int TargetAclHandle
        {
            get { return _parser.TargetAclHandle; }
        }

        public void BeginProbe(Guid marker)
        {
            _parser.SetProbeMarker(marker);
        }

        public void SetIgnoredAttrHandles(IEnumerable<ushort> handles)
        {
            _parser.SetIgnoredAttrHandles(handles);
        }

        public static bool EnsureBthPortEtwParameters(Action<string> log)
        {
            bool changed = false;
            try
            {
                bool needSensitive = true;
                bool needMaxBytes = true;
                bool needDropLarge = true;

                using (RegistryKey readKey = Registry.LocalMachine.OpenSubKey(BthPortParamsKey, false))
                {
                    if (readKey != null)
                    {
                        object v1 = readKey.GetValue("EtwLogSensitiveData");
                        if (v1 is int && (int)v1 == 1) needSensitive = false;
                        object v2 = readKey.GetValue("MaxEtwBytes");
                        if (v2 is int && (int)v2 >= 0x400) needMaxBytes = false;
                        object v3 = readKey.GetValue("EtwDropLargeEvents");
                        if (v3 is int && (int)v3 == 0) needDropLarge = false;
                    }
                }

                if (!needSensitive && !needMaxBytes && !needDropLarge)
                {
                    return false;
                }

                if (!NativeMethods.IsRunAsAdmin())
                {
                    if (log != null) log("BthPort ETW 参数未就绪，需要管理员权限写入注册表");
                    return false;
                }

                using (RegistryKey writeKey = Registry.LocalMachine.CreateSubKey(BthPortParamsKey))
                {
                    if (writeKey != null)
                    {
                        if (needSensitive)
                        {
                            writeKey.SetValue("EtwLogSensitiveData", 1, RegistryValueKind.DWord);
                            changed = true;
                        }
                        if (needMaxBytes)
                        {
                            writeKey.SetValue("MaxEtwBytes", 0x400, RegistryValueKind.DWord);
                            changed = true;
                        }
                        if (needDropLarge)
                        {
                            writeKey.SetValue("EtwDropLargeEvents", 0, RegistryValueKind.DWord);
                            changed = true;
                        }
                    }
                }

                if (changed && log != null)
                {
                    log("已写入 BthPort ETW 注册表参数（EtwLogSensitiveData=1, MaxEtwBytes=0x400, EtwDropLargeEvents=0）；若仍收到截断报文，请开关一次蓝牙或重启电脑使其生效");
                }
            }
            catch (Exception ex)
            {
                if (log != null) log("写入 BthPort ETW 注册表参数失败：" + ex.Message);
            }
            return changed;
        }

        public bool Start()
        {
            lock (_ctlLock)
            {
                if (_disposed)
                {
                    return false;
                }
                if (_active)
                {
                    return true;
                }
            }

            if (!NativeMethods.IsRunAsAdmin())
            {
                Log("未以管理员权限运行，跳过 BthPort ETW 按键监听");
                return false;
            }

            EnsureBthPortEtwParameters(_log);

            try
            {
                AllocateBuffers();
                ResetPropertiesBuffer(_propsBuf);

                ulong sessionHandle = 0;
                uint startRes = StartTraceW(out sessionHandle, SessionName, _propsBuf);
                if (startRes == ERROR_ALREADY_EXISTS)
                {
                    Log("检测到残留 BthPort ETW 会话，正在清理并重启…");
                    ResetPropertiesBuffer(_flushPropsBuf);
                    ControlTraceW(0, SessionName, _flushPropsBuf, EVENT_TRACE_CONTROL_STOP);
                    ResetPropertiesBuffer(_propsBuf);
                    startRes = StartTraceW(out sessionHandle, SessionName, _propsBuf);
                }

                if (startRes != ERROR_SUCCESS)
                {
                    Log("BthPort ETW StartTraceW 失败，错误码=" + startRes);
                    FreeBuffers();
                    return false;
                }

                lock (_ctlLock)
                {
                    _sessionHandle = sessionHandle;
                }

                Guid provider = BthPortProviderGuid;
                uint enRes = EnableTraceEx2(
                    sessionHandle,
                    ref provider,
                    EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    5,
                    0x8000000000000000UL,
                    0,
                    0,
                    IntPtr.Zero);
                if (enRes != ERROR_SUCCESS)
                {
                    Log("BthPort ETW EnableTraceEx2 失败，错误码=" + enRes);
                    StopInternal();
                    return false;
                }

                _callbackPin = new EventRecordCallbackDelegate(OnEventRecord);
                EVENT_TRACE_LOGFILEW logFile = new EVENT_TRACE_LOGFILEW();
                logFile.LoggerName = _sessionNamePtr;
                logFile.ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD;
                logFile.EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callbackPin);

                ulong traceHandle = OpenTraceW(ref logFile);
                if (traceHandle == INVALID_PROCESSTRACE_HANDLE)
                {
                    int err = Marshal.GetLastWin32Error();
                    Log("BthPort ETW OpenTraceW 失败，错误码=" + err);
                    StopInternal();
                    return false;
                }

                lock (_ctlLock)
                {
                    _traceHandle = traceHandle;
                    _active = true;
                }

                _workerThread = new Thread(ConsumeLoop);
                _workerThread.IsBackground = true;
                _workerThread.Name = "RemoteTalk-BthPort-ETW";
                _workerThread.Start(traceHandle);

                _flushTimer = new System.Threading.Timer(OnFlushTick, null, 40, 40);
                Log("BthPort ETW 按键监听已启动（会话 " + SessionName + "）");
                return true;
            }
            catch (Exception ex)
            {
                Log("BthPort ETW 启动异常：" + ex.Message);
                StopInternal();
                return false;
            }
        }

        private void ConsumeLoop(object state)
        {
            ulong handle = (ulong)state;
            try
            {
                uint res = ProcessTrace(new ulong[] { handle }, 1, IntPtr.Zero, IntPtr.Zero);
                if (res != ERROR_SUCCESS && res != ERROR_CANCELLED)
                {
                    Log("BthPort ETW ProcessTrace 退出，状态码=" + res);
                }
            }
            catch (Exception ex)
            {
                Log("BthPort ETW ProcessTrace 异常：" + ex.Message);
            }
        }

        private void OnFlushTick(object state)
        {
            lock (_ctlLock)
            {
                if (_disposed || !_active || _sessionHandle == 0 || _flushPropsBuf == IntPtr.Zero)
                {
                    return;
                }
                ResetPropertiesBuffer(_flushPropsBuf);
                ControlTraceW(_sessionHandle, SessionName, _flushPropsBuf, EVENT_TRACE_CONTROL_FLUSH);
            }
        }

        private void OnEventRecord(IntPtr pRecord)
        {
            try
            {
                if (pRecord == IntPtr.Zero)
                {
                    return;
                }
                EVENT_RECORD rec = (EVENT_RECORD)Marshal.PtrToStructure(pRecord, typeof(EVENT_RECORD));
                if (rec.EventHeader.Id != BthPortPacketEventId || rec.EventHeader.ProviderId != BthPortProviderGuid)
                {
                    return;
                }

                byte[] kindBytes = ReadProperty(pRecord, _propTypeNamePtr, 1);
                if (kindBytes == null || kindBytes.Length != 1)
                {
                    return;
                }
                byte bipType = kindBytes[0];
                if (bipType != 2 && bipType != 3 && bipType != 4)
                {
                    return;
                }

                byte[] lenBytes = ReadProperty(pRecord, _propDataLenNamePtr, 4);
                byte[] pktBytes = ReadProperty(pRecord, _propDataNamePtr, 65536);
                if (lenBytes == null || lenBytes.Length != 4 || pktBytes == null)
                {
                    return;
                }
                int declaredLen = lenBytes[0] | (lenBytes[1] << 8) | (lenBytes[2] << 16) | (lenBytes[3] << 24);
                if (declaredLen != pktBytes.Length)
                {
                    return;
                }

                _parser.FeedPacket(bipType, pktBytes);
            }
            catch
            {
            }
        }

        private static byte[] ReadProperty(IntPtr pEvent, IntPtr propNamePtr, uint maxLen)
        {
            PROPERTY_DATA_DESCRIPTOR desc = new PROPERTY_DATA_DESCRIPTOR();
            desc.PropertyName = (ulong)propNamePtr.ToInt64();
            desc.ArrayIndex = 0xFFFFFFFF;
            desc.Reserved = 0;

            uint size = 0;
            uint res = TdhGetPropertySize(pEvent, 0, IntPtr.Zero, 1, ref desc, out size);
            if (res != ERROR_SUCCESS || size == 0 || size > maxLen)
            {
                return null;
            }

            byte[] buffer = new byte[size];
            res = TdhGetProperty(pEvent, 0, IntPtr.Zero, 1, ref desc, size, buffer);
            if (res != ERROR_SUCCESS)
            {
                return null;
            }
            return buffer;
        }

        private void AllocateBuffers()
        {
            FreeBuffers();
            _propsBuf = Marshal.AllocHGlobal(PropertiesAllocSize);
            _flushPropsBuf = Marshal.AllocHGlobal(PropertiesAllocSize);
            _sessionNamePtr = Marshal.StringToHGlobalUni(SessionName);
            _propTypeNamePtr = Marshal.StringToHGlobalUni("BIP_Type");
            _propDataNamePtr = Marshal.StringToHGlobalUni("BIP_Data");
            _propDataLenNamePtr = Marshal.StringToHGlobalUni("BIP_DataLen");
        }

        private static void ResetPropertiesBuffer(IntPtr buf)
        {
            byte[] zeros = new byte[PropertiesAllocSize];
            Marshal.Copy(zeros, 0, buf, PropertiesAllocSize);

            EVENT_TRACE_PROPERTIES props = new EVENT_TRACE_PROPERTIES();
            props.Wnode.BufferSize = (uint)PropertiesAllocSize;
            props.Wnode.Guid = SessionGuid;
            props.Wnode.ClientContext = 2;
            props.Wnode.Flags = WNODE_FLAG_TRACED_GUID;
            props.BufferSize = 64;
            props.MinimumBuffers = 4;
            props.MaximumBuffers = 16;
            props.LogFileMode = EVENT_TRACE_REAL_TIME_MODE;
            props.FlushTimer = 1;
            props.LoggerNameOffset = NameOffset;
            Marshal.StructureToPtr(props, buf, false);

            byte[] nameBytes = System.Text.Encoding.Unicode.GetBytes(SessionName + "\0");
            Marshal.Copy(nameBytes, 0, new IntPtr(buf.ToInt64() + NameOffset), nameBytes.Length);
        }

        private void FreeBuffers()
        {
            if (_propsBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_propsBuf); _propsBuf = IntPtr.Zero; }
            if (_flushPropsBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_flushPropsBuf); _flushPropsBuf = IntPtr.Zero; }
            if (_sessionNamePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_sessionNamePtr); _sessionNamePtr = IntPtr.Zero; }
            if (_propTypeNamePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_propTypeNamePtr); _propTypeNamePtr = IntPtr.Zero; }
            if (_propDataNamePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_propDataNamePtr); _propDataNamePtr = IntPtr.Zero; }
            if (_propDataLenNamePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_propDataLenNamePtr); _propDataLenNamePtr = IntPtr.Zero; }
        }

        private void StopInternal()
        {
            System.Threading.Timer timer = null;
            ulong sessionHandle;
            ulong traceHandle;
            Thread worker;

            lock (_ctlLock)
            {
                _active = false;
                timer = _flushTimer;
                _flushTimer = null;
                sessionHandle = _sessionHandle;
                _sessionHandle = 0;
                traceHandle = _traceHandle;
                _traceHandle = INVALID_PROCESSTRACE_HANDLE;
                worker = _workerThread;
                _workerThread = null;
            }

            if (timer != null)
            {
                try { timer.Dispose(); } catch { }
            }

            if (sessionHandle != 0 && _flushPropsBuf != IntPtr.Zero)
            {
                try
                {
                    ResetPropertiesBuffer(_flushPropsBuf);
                    ControlTraceW(sessionHandle, SessionName, _flushPropsBuf, EVENT_TRACE_CONTROL_STOP);
                }
                catch { }
            }

            if (traceHandle != INVALID_PROCESSTRACE_HANDLE)
            {
                try
                {
                    uint r = CloseTrace(traceHandle);
                    if (r != ERROR_SUCCESS && r != ERROR_CTX_CLOSE_PENDING)
                    {
                        Log("BthPort ETW CloseTrace 返回状态码=" + r);
                    }
                }
                catch { }
            }

            if (worker != null)
            {
                try { worker.Join(2000); } catch { }
            }

            _parser.Reset();
            FreeBuffers();
        }

        private void Log(string message)
        {
            if (_log != null)
            {
                _log(message);
            }
        }

        public void Dispose()
        {
            lock (_ctlLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
            }
            StopInternal();
        }
    }
}
