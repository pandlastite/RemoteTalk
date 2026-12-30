using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace RemoteTalk
{
    public sealed class AtvvVoiceEngine : IDisposable
    {
        private readonly object _stateLock = new object();
        private readonly object _logLock = new object();
        private readonly ImaAdpcmDecoder _decoder = new ImaAdpcmDecoder();
        private readonly VoiceDsp _dsp = new VoiceDsp();
        private readonly WaveOutSink _sink = new WaveOutSink();
        private readonly List<byte> _audioBuf = new List<byte>(512);
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private bool _enabled = true;
        private bool _disposed = false;
        private bool _connecting = false;
        private bool _connected = false;
        private bool _handshakeReady = false;
        private bool _streaming = false;
        private int _frameSize = 160;
        private byte? _streamId = null;
        private long _nextKeepaliveMs = 0;
        private long _streamStartedMs = 0;
        private long _lastAudioMs = 0;
        private int _packetsReceived = 0;
        private int _keepaliveCount = 0;
        private float _audioLevel = 0f;
        private bool _hasPendingSync = false;
        private int _pendingPred = 0;
        private int _pendingIdx = 0;
        private int _syncWaitFrames = 0;
        private string _remoteName = "";
        private string _outputDeviceName = "";
        private string _statusText = "等待启动";
        private readonly List<string> _logLines = new List<string>(220);
        private readonly string _logPath;

        private BluetoothLEDevice _bleDevice;
        private GattDeviceService _service;
        private GattCharacteristic _txChar;
        private GattCharacteristic _rxChar;
        private GattCharacteristic _ctlChar;
        private System.Threading.Timer _tickTimer;
        private long _nextReconnectMs = 0;

        public event Action OnStateChanged;
        public event Action<bool> OnVoiceStreamStateChanged;
        public event Action<BluetoothLEDevice, ushort[]> OnBleConnected;

        public AtvvVoiceEngine(string outputDeviceName, float gain, bool enabled)
        {
            _outputDeviceName = outputDeviceName ?? "";
            _dsp.Gain = gain;
            _enabled = enabled;
            _decoder.HighNibbleFirst = true;

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            _logPath = Path.Combine(Path.Combine(appData, "RemoteTalk"), "atvv.log");
        }

        public bool Enabled
        {
            get { lock (_stateLock) { return _enabled; } }
            set
            {
                bool changed = false;
                lock (_stateLock)
                {
                    if (_enabled != value)
                    {
                        _enabled = value;
                        changed = true;
                    }
                }
                if (changed)
                {
                    if (value)
                    {
                        Log("启用 BLE ATVV 遥控器麦克风");
                        _nextReconnectMs = 0;
                        TriggerConnectAsync();
                    }
                    else
                    {
                        Log("暂停 BLE ATVV 遥控器麦克风");
                        Disconnect(false);
                        SetStatus("已停用遥控器麦克风");
                    }
                    RaiseStateChanged();
                }
            }
        }

        public float Gain
        {
            get { lock (_stateLock) { return _dsp.Gain; } }
            set
            {
                lock (_stateLock)
                {
                    _dsp.Gain = value;
                }
                Log(string.Format("语音增益已调整为 {0:0.#}x", _dsp.Gain));
            }
        }

        public string OutputDeviceName
        {
            get { lock (_stateLock) { return _outputDeviceName; } }
            set
            {
                lock (_stateLock)
                {
                    _outputDeviceName = value ?? "";
                }
                _sink.Close();
                Log("输出设备已切换：" + (string.IsNullOrEmpty(value) ? "自动选择 CABLE Input" : value));
            }
        }

        public bool IsConnected
        {
            get { lock (_stateLock) { return _connected; } }
        }

        public bool IsHandshakeReady
        {
            get { lock (_stateLock) { return _handshakeReady; } }
        }

        public bool IsStreaming
        {
            get { lock (_stateLock) { return _streaming; } }
        }

        public int FrameSize
        {
            get { lock (_stateLock) { return _frameSize; } }
        }

        public int PacketsReceived
        {
            get { lock (_stateLock) { return _packetsReceived; } }
        }

        public int KeepaliveCount
        {
            get { lock (_stateLock) { return _keepaliveCount; } }
        }

        public float AudioLevel
        {
            get { lock (_stateLock) { return _audioLevel; } }
        }

        public string RemoteName
        {
            get { lock (_stateLock) { return _remoteName; } }
        }

        public string StatusText
        {
            get { lock (_stateLock) { return _statusText; } }
        }

        public string LogFilePath
        {
            get { return _logPath; }
        }

        public void Start()
        {
            if (_tickTimer == null)
            {
                _tickTimer = new System.Threading.Timer(OnTick, null, 250, 250);
            }
            if (Enabled)
            {
                SetStatus("正在连接 G9N9N 语音服务…");
                TriggerConnectAsync();
            }
            else
            {
                SetStatus("已停用遥控器麦克风");
            }
        }

        public void Reconnect()
        {
            Log("手动触发重连 BLE ATVV 语音服务");
            Disconnect(false);
            if (Enabled)
            {
                _nextReconnectMs = 0;
                TriggerConnectAsync();
            }
        }

        private void OnTick(object state)
        {
            if (_disposed || !Enabled)
            {
                return;
            }

            long now = _clock.ElapsedMilliseconds;
            bool shouldReconnect = false;
            bool shouldCloseStalled = false;
            byte? keepaliveStreamId = null;
            byte? closeStreamId = null;
            bool connected;

            lock (_stateLock)
            {
                connected = _connected;
                if (!connected && !_connecting && now >= _nextReconnectMs)
                {
                    shouldReconnect = true;
                    _nextReconnectMs = now + 3000;
                }
                else if (_streaming)
                {
                    long refMs = _packetsReceived > 0 ? _lastAudioMs : _streamStartedMs;
                    if (now - refMs >= 3000)
                    {
                        shouldCloseStalled = true;
                        closeStreamId = _streamId;
                    }
                    else if (_streamId.HasValue && now >= _nextKeepaliveMs)
                    {
                        keepaliveStreamId = _streamId.Value;
                        _nextKeepaliveMs = now + 5000;
                        _keepaliveCount++;
                    }
                }
                else if (_audioLevel > 0f)
                {
                    _audioLevel = 0f;
                }
            }

            _sink.ReclaimCompleted();

            if (shouldReconnect)
            {
                TriggerConnectAsync();
            }
            else if (shouldCloseStalled)
            {
                if (closeStreamId.HasValue)
                {
                    WriteTxAsync(AtvvProtocol.BuildMicCloseCommand(closeStreamId.Value));
                }
                Log("连续 3 秒未收到音频数据，自动结束本次语音流");
                StopStreaming("语音流超时结束");
            }
            else if (keepaliveStreamId.HasValue)
            {
                WriteTxAsync(AtvvProtocol.BuildMicExtendCommand(keepaliveStreamId.Value));
            }
        }

        private void TriggerConnectAsync()
        {
            lock (_stateLock)
            {
                if (_disposed || !_enabled || _connecting || _connected)
                {
                    return;
                }
                _connecting = true;
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ConnectWorker();
                }
                catch (Exception ex)
                {
                    Log("ATVV 连接异常：" + ex.Message);
                    Disconnect(true);
                    SetStatus("等待遥控器连接（" + ex.Message + "）");
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _connecting = false;
                        if (!_connected)
                        {
                            _nextReconnectMs = _clock.ElapsedMilliseconds + 3000;
                        }
                    }
                    RaiseStateChanged();
                }
            });
        }

        private static T Await<T>(IAsyncOperation<T> operation)
        {
            using (ManualResetEventSlim done = new ManualResetEventSlim(false))
            {
                operation.Completed = delegate(IAsyncOperation<T> asyncInfo, AsyncStatus asyncStatus)
                {
                    done.Set();
                };
                if (!done.Wait(15000))
                {
                    try { operation.Cancel(); } catch { }
                    throw new TimeoutException("BLE 操作超时");
                }
                return operation.GetResults();
            }
        }

        private void ConnectWorker()
        {
            SetStatus("正在搜索已配对的 G9N9N ATVV 语音服务…");
            string selector = GattDeviceService.GetDeviceSelectorFromUuid(AtvvProtocol.ServiceUuid);
            DeviceInformationCollection devs = Await<DeviceInformationCollection>(DeviceInformation.FindAllAsync(selector));
            if (devs == null || devs.Count == 0)
            {
                Log("未找到已配对的 ATVV 语音服务 (AB5E0001)");
                SetStatus("等待遥控器配对 / 连接");
                return;
            }

            DeviceInformation target = devs[0];
            GattDeviceService service = Await<GattDeviceService>(GattDeviceService.FromIdAsync(target.Id));
            if (service == null)
            {
                Log("打开 ATVV GATT 服务失败：" + target.Id);
                SetStatus("无法打开遥控器语音服务");
                return;
            }

            BluetoothLEDevice bleDev = null;
            try
            {
#pragma warning disable 0618
                bleDev = service.Device;
#pragma warning restore 0618
            }
            catch
            {
            }

            GattCharacteristicsResult cr = Await<GattCharacteristicsResult>(service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached));
            if (cr == null || cr.Status != GattCommunicationStatus.Success)
            {
                cr = Await<GattCharacteristicsResult>(service.GetCharacteristicsAsync());
            }
            if (cr == null || cr.Status != GattCommunicationStatus.Success || cr.Characteristics == null)
            {
                string st = cr != null ? cr.Status.ToString() : "null";
                Log("枚举 ATVV 特征失败：" + st);
                service.Dispose();
                SetStatus("枚举遥控器语音特征失败：" + st);
                return;
            }

            GattCharacteristic tx = null;
            GattCharacteristic rx = null;
            GattCharacteristic ctl = null;
            for (int i = 0; i < cr.Characteristics.Count; i++)
            {
                GattCharacteristic ch = cr.Characteristics[i];
                if (ch.Uuid == AtvvProtocol.TxUuid) tx = ch;
                else if (ch.Uuid == AtvvProtocol.RxUuid) rx = ch;
                else if (ch.Uuid == AtvvProtocol.CtlUuid) ctl = ch;
            }

            if (tx == null || rx == null || ctl == null)
            {
                Log("ATVV 特征不完整：TX=" + (tx != null) + ", RX=" + (rx != null) + ", CTL=" + (ctl != null));
                service.Dispose();
                SetStatus("遥控器语音特征不完整");
                return;
            }

            GattCommunicationStatus rxSub = Await<GattCommunicationStatus>(
                rx.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify));
            GattCommunicationStatus ctlSub = Await<GattCommunicationStatus>(
                ctl.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify));
            Log(string.Format("订阅通知结果：RX={0}, CTL={1}, TXProps={2}", rxSub, ctlSub, tx.CharacteristicProperties));

            if (rxSub != GattCommunicationStatus.Success || ctlSub != GattCommunicationStatus.Success)
            {
                service.Dispose();
                SetStatus(string.Format("订阅语音通知失败（RX={0}, CTL={1}）", rxSub, ctlSub));
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || !_enabled)
                {
                    service.Dispose();
                    return;
                }
                _bleDevice = bleDev;
                _service = service;
                _txChar = tx;
                _rxChar = rx;
                _ctlChar = ctl;
                _remoteName = !string.IsNullOrEmpty(target.Name) ? target.Name : "Chromecast Remote";
                _connected = true;
                _handshakeReady = false;
                _frameSize = 160;
            }

            if (bleDev != null)
            {
                bleDev.ConnectionStatusChanged += OnBleConnectionStatusChanged;
            }
            rx.ValueChanged += OnRxValueChanged;
            ctl.ValueChanged += OnCtlValueChanged;

            bool capsOk = WriteTxSync(tx, AtvvProtocol.BuildGetCapsCommand());
            Log(string.Format("已连接 {0}，发送 GET_CAPS={1}", _remoteName, capsOk));
            SetStatus("已连接 " + _remoteName + "，等待 ATVV 握手应答…");

            Action<BluetoothLEDevice, ushort[]> bleHandler = OnBleConnected;
            if (bleHandler != null && bleDev != null)
            {
                ushort[] ignored = new ushort[]
                {
                    rx.AttributeHandle,
                    (ushort)(rx.AttributeHandle + 1),
                    ctl.AttributeHandle,
                    (ushort)(ctl.AttributeHandle + 1),
                    0x3C,
                    0x3F
                };
                bleHandler(bleDev, ignored);
            }
        }

        public void SendUuidProbeAsync(Guid marker)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                BluetoothLEDevice dev;
                lock (_stateLock)
                {
                    dev = _bleDevice;
                }
                if (dev == null)
                {
                    return;
                }
                try
                {
                    GattDeviceServicesResult res = Await<GattDeviceServicesResult>(
                        dev.GetGattServicesForUuidAsync(marker, BluetoothCacheMode.Uncached));
                    if (res != null && res.Services != null)
                    {
                        for (int i = 0; i < res.Services.Count; i++)
                        {
                            try { res.Services[i].Dispose(); } catch { }
                        }
                    }
                    Log("BthPort ETW 探测请求已发送：" + marker.ToString("N"));
                }
                catch (Exception ex)
                {
                    Log("BthPort ETW 探测请求失败：" + ex.Message);
                }
            });
        }

        private void OnBleConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
            {
                Log("BLE 连接已断开");
                Disconnect(true);
                SetStatus("遥控器已断开，等待自动重连…");
                RaiseStateChanged();
            }
        }

        private void OnRxValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            byte[] data = ReadBufferBytes(args.CharacteristicValue);
            if (data == null || data.Length == 0)
            {
                return;
            }

            short[] pcmToWrite = null;
            float peakLevel = 0f;

            lock (_stateLock)
            {
                if (!_streaming)
                {
                    return;
                }
                _packetsReceived++;
                _lastAudioMs = _clock.ElapsedMilliseconds;
                _audioBuf.AddRange(data);

                List<short> outSamples = null;
                while (_audioBuf.Count >= _frameSize)
                {
                    byte[] frame = new byte[_frameSize];
                    _audioBuf.CopyTo(0, frame, 0, _frameSize);
                    _audioBuf.RemoveRange(0, _frameSize);

                    if (_hasPendingSync)
                    {
                        if (_syncWaitFrames <= 0)
                        {
                            _decoder.Sync(_pendingPred, _pendingIdx);
                            _hasPendingSync = false;
                        }
                        else
                        {
                            _syncWaitFrames--;
                        }
                    }

                    float[] decoded = _decoder.Decode(frame, 0, frame.Length);
                    float framePeak;
                    short[] framePcm = _dsp.ProcessToPcm16(decoded, out framePeak);
                    if (framePeak > peakLevel)
                    {
                        peakLevel = framePeak;
                    }
                    if (outSamples == null)
                    {
                        outSamples = new List<short>(framePcm.Length);
                    }
                    outSamples.AddRange(framePcm);
                }

                if (outSamples != null && outSamples.Count > 0)
                {
                    pcmToWrite = outSamples.ToArray();
                    _audioLevel = peakLevel;
                }
            }

            if (pcmToWrite != null)
            {
                _sink.WriteSamples(pcmToWrite);
            }
        }

        private void OnCtlValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            byte[] d = ReadBufferBytes(args.CharacteristicValue);
            if (d == null || d.Length == 0)
            {
                return;
            }

            byte op = d[0];
            if (op == 0x0B) // CAPS_RESP
            {
                int fs;
                if (AtvvProtocol.TryParseCapsFrameSize(d, out fs))
                {
                    lock (_stateLock)
                    {
                        _frameSize = fs;
                        _handshakeReady = true;
                    }
                    Log(string.Format("ATVV 握手完成：frameSize={0}, raw={1}", fs, BitConverter.ToString(d)));
                }
                else
                {
                    lock (_stateLock)
                    {
                        _handshakeReady = true;
                    }
                    Log("ATVV 收到能力应答：" + BitConverter.ToString(d));
                }
                SetStatus(string.Format("ATVV 已握手（帧长 {0}）· 待机中", _frameSize));
                RaiseStateChanged();
            }
            else if (op == 0x08) // START_SEARCH: must reply MIC_OPEN (0C 00) when not already streaming
            {
                if (IsStreaming)
                {
                    Log("已在收音中，忽略重复 START_SEARCH (0x08)");
                }
                else
                {
                    Log("收到 START_SEARCH (0x08)，回应 MIC_OPEN (0C 00)");
                    WriteTxAsync(AtvvProtocol.BuildMicOpenCommand());
                }
            }
            else if (op == 0x0A) // AUDIO_SYNC
            {
                int pred;
                int idx;
                if (AtvvProtocol.TryParseAudioSync(d, out pred, out idx))
                {
                    lock (_stateLock)
                    {
                        _pendingPred = pred;
                        _pendingIdx = idx;
                        _hasPendingSync = true;
                        _syncWaitFrames = _audioBuf.Count == 0 ? 0 : 1;
                    }
                }
            }
            else if (op == 0x04) // AUDIO_START
            {
                byte sid;
                bool hasSid = AtvvProtocol.TryParseAudioStartStreamId(d, out sid);
                Log(string.Format("收到 AUDIO_START (0x04)：hasStreamId={0}, sid={1}, raw={2}", hasSid, sid, BitConverter.ToString(d)));
                StartStreaming(hasSid ? (byte?)sid : null);
            }
            else if (op == 0x00) // AUDIO_STOP
            {
                if (IsStreaming)
                {
                    string reason = d.Length >= 2 ? string.Format("0x{0:X2}", d[1]) : "?";
                    Log("收到 AUDIO_STOP (0x00)，原因=" + reason);
                    StopStreaming("已结束收音");
                }
            }
            else if (op == 0x0C) // Command error
            {
                Log("遥控器拒绝语音命令：" + BitConverter.ToString(d));
            }
        }

        private void StartStreaming(byte? streamId)
        {
            string savedOut;
            bool alreadyStreaming;
            lock (_stateLock)
            {
                alreadyStreaming = _streaming;
                savedOut = _outputDeviceName;
                if (!alreadyStreaming)
                {
                    _decoder.Reset();
                    _dsp.Reset();
                    _audioBuf.Clear();
                    _hasPendingSync = false;
                    _syncWaitFrames = 0;
                    _packetsReceived = 0;
                    _keepaliveCount = 0;
                    _audioLevel = 0f;
                    _streamStartedMs = _clock.ElapsedMilliseconds;
                    _lastAudioMs = _streamStartedMs;
                    _streamId = streamId;
                    _nextKeepaliveMs = _streamStartedMs + 5000;
                    _streaming = true;
                }
            }

            if (alreadyStreaming)
            {
                return;
            }

            List<WaveOutDeviceInfo> devices = WaveOutSink.ListDevices();
            int devId = WaveOutSink.ResolveDeviceId(devices, savedOut);
            if (devId < 0)
            {
                Log("未找到可用音频输出设备（请确认已安装 VB-Audio Virtual Cable）");
                SetStatus("未找到虚拟声卡输出设备");
            }
            else
            {
                string err;
                if (!_sink.Open(devId, out err))
                {
                    Log("打开虚拟声卡失败：" + err);
                    SetStatus("打开输出设备失败：" + err);
                }
                else
                {
                    string devName = devId.ToString();
                    for (int i = 0; i < devices.Count; i++)
                    {
                        if (devices[i].DeviceId == devId) { devName = devices[i].Name; break; }
                    }
                    Log("开始语音流 → " + devName);
                    SetStatus("正在收音 → " + devName);
                }
            }

            Action<bool> handler = OnVoiceStreamStateChanged;
            if (handler != null)
            {
                handler(true);
            }
            RaiseStateChanged();
        }

        private void StopStreaming(string reasonText)
        {
            bool wasStreaming;
            int pkts;
            int ka;
            lock (_stateLock)
            {
                wasStreaming = _streaming;
                pkts = _packetsReceived;
                ka = _keepaliveCount;
                _streaming = false;
                _streamId = null;
                _audioLevel = 0f;
                _audioBuf.Clear();
                _hasPendingSync = false;
            }

            if (!wasStreaming)
            {
                return;
            }

            _sink.WriteTrailingSilence(160);
            Log(string.Format("语音流结束：共 {0} 包，保活 {1} 次", pkts, ka));

            if (IsConnected)
            {
                SetStatus(string.Format("ATVV 已握手（帧长 {0}）· 上次收到 {1} 包", _frameSize, pkts));
            }
            else if (!string.IsNullOrEmpty(reasonText))
            {
                SetStatus(reasonText);
            }

            Action<bool> handler = OnVoiceStreamStateChanged;
            if (handler != null)
            {
                handler(false);
            }
            RaiseStateChanged();
        }

        private void Disconnect(bool emitStreamStop)
        {
            BluetoothLEDevice bleDev;
            GattDeviceService service;
            GattCharacteristic rx;
            GattCharacteristic ctl;
            bool wasStreaming;

            lock (_stateLock)
            {
                bleDev = _bleDevice;
                service = _service;
                rx = _rxChar;
                ctl = _ctlChar;
                wasStreaming = _streaming;

                _bleDevice = null;
                _service = null;
                _txChar = null;
                _rxChar = null;
                _ctlChar = null;
                _connected = false;
                _handshakeReady = false;
                _streaming = false;
                _streamId = null;
                _audioLevel = 0f;
                _audioBuf.Clear();
                _hasPendingSync = false;
            }

            if (rx != null) { try { rx.ValueChanged -= OnRxValueChanged; } catch { } }
            if (ctl != null) { try { ctl.ValueChanged -= OnCtlValueChanged; } catch { } }
            if (bleDev != null) { try { bleDev.ConnectionStatusChanged -= OnBleConnectionStatusChanged; } catch { } }
            if (service != null) { try { service.Dispose(); } catch { } }

            if (wasStreaming && emitStreamStop)
            {
                _sink.WriteTrailingSilence(160);
                Action<bool> handler = OnVoiceStreamStateChanged;
                if (handler != null)
                {
                    handler(false);
                }
            }
        }

        private void WriteTxAsync(byte[] payload)
        {
            GattCharacteristic tx;
            lock (_stateLock)
            {
                tx = _txChar;
            }
            if (tx == null || payload == null || payload.Length == 0)
            {
                return;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                WriteTxSync(tx, payload);
            });
        }

        private bool WriteTxSync(GattCharacteristic tx, byte[] payload)
        {
            try
            {
                DataWriter writer = new DataWriter();
                writer.WriteBytes(payload);
                IBuffer buffer = writer.DetachBuffer();
                GattWriteOption opt = (tx.CharacteristicProperties & GattCharacteristicProperties.Write) != 0
                    ? GattWriteOption.WriteWithResponse
                    : GattWriteOption.WriteWithoutResponse;
                GattCommunicationStatus status = Await<GattCommunicationStatus>(tx.WriteValueAsync(buffer, opt));
                return status == GattCommunicationStatus.Success;
            }
            catch (Exception ex)
            {
                Log("TX 写入失败：" + ex.Message);
                return false;
            }
        }

        private static byte[] ReadBufferBytes(IBuffer buffer)
        {
            if (buffer == null || buffer.Length == 0)
            {
                return new byte[0];
            }
            byte[] bytes = new byte[buffer.Length];
            DataReader reader = DataReader.FromBuffer(buffer);
            reader.ReadBytes(bytes);
            return bytes;
        }

        private void SetStatus(string text)
        {
            lock (_stateLock)
            {
                _statusText = text;
            }
            RaiseStateChanged();
        }

        private void RaiseStateChanged()
        {
            Action handler = OnStateChanged;
            if (handler != null)
            {
                handler();
            }
        }

        public void Log(string message)
        {
            string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}", DateTime.Now, message);
            lock (_logLock)
            {
                _logLines.Add(line);
                if (_logLines.Count > 200)
                {
                    _logLines.RemoveRange(0, _logLines.Count - 200);
                }
                try
                {
                    string dir = Path.GetDirectoryName(_logPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.WriteAllLines(_logPath, _logLines.ToArray(), Encoding.UTF8);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            lock (_stateLock)
            {
                _disposed = true;
                _enabled = false;
            }
            if (_tickTimer != null)
            {
                _tickTimer.Dispose();
                _tickTimer = null;
            }
            Disconnect(false);
            _sink.Dispose();
        }
    }
}
