using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace RemoteTalk
{
    public sealed class WaveOutDeviceInfo
    {
        public int DeviceId { get; set; }
        public string Name { get; set; }

        public override string ToString()
        {
            return Name;
        }
    }

    public sealed class WaveOutSink : IDisposable
    {
        private const uint CALLBACK_NULL = 0x00000000;
        private const uint MMSYSERR_NOERROR = 0;
        private const ushort WAVE_FORMAT_PCM = 1;
        private const uint WHDR_DONE = 0x00000001;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WAVEOUTCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll")]
        private static extern uint waveOutGetNumDevs();

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern uint waveOutGetDevCaps(IntPtr uDeviceID, out WAVEOUTCAPS pwoc, uint cbwoc);

        [DllImport("winmm.dll")]
        private static extern uint waveOutOpen(
            out IntPtr phwo,
            uint uDeviceID,
            ref WAVEFORMATEX pwfx,
            IntPtr dwCallback,
            IntPtr dwInstance,
            uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        private static extern uint waveOutReset(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern uint waveOutClose(IntPtr hwo);

        private sealed class PendingBuffer
        {
            public byte[] Data;
            public GCHandle DataPin;
            public IntPtr HeaderPtr;
        }

        private readonly object _lock = new object();
        private IntPtr _hWaveOut = IntPtr.Zero;
        private int _openedDeviceId = -1;
        private readonly List<PendingBuffer> _pending = new List<PendingBuffer>();

        public bool IsOpen
        {
            get
            {
                lock (_lock)
                {
                    return _hWaveOut != IntPtr.Zero;
                }
            }
        }

        public int OpenedDeviceId
        {
            get
            {
                lock (_lock)
                {
                    return _openedDeviceId;
                }
            }
        }

        public static List<WaveOutDeviceInfo> ListDevices()
        {
            List<WaveOutDeviceInfo> list = new List<WaveOutDeviceInfo>();
            uint count = waveOutGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf(typeof(WAVEOUTCAPS));
            for (uint i = 0; i < count; i++)
            {
                WAVEOUTCAPS caps;
                if (waveOutGetDevCaps(new IntPtr(i), out caps, capsSize) == MMSYSERR_NOERROR)
                {
                    WaveOutDeviceInfo info = new WaveOutDeviceInfo();
                    info.DeviceId = (int)i;
                    info.Name = caps.szPname ?? ("设备 " + i.ToString());
                    list.Add(info);
                }
            }
            return list;
        }

        // Prefers exact "CABLE Input" (not "16ch"), because VB-Audio Virtual Cable maps CABLE Input -> CABLE Output.
        public static int FindPreferredVirtualCableIndex(List<WaveOutDeviceInfo> devices)
        {
            if (devices == null || devices.Count == 0)
            {
                return -1;
            }
            for (int i = 0; i < devices.Count; i++)
            {
                string name = (devices[i].Name ?? "").ToLowerInvariant();
                if (name.Contains("cable input") && !name.Contains("16ch"))
                {
                    return i;
                }
            }
            for (int i = 0; i < devices.Count; i++)
            {
                string name = (devices[i].Name ?? "").ToLowerInvariant();
                if (name.Contains("cable in") && !name.Contains("16ch"))
                {
                    return i;
                }
            }
            for (int i = 0; i < devices.Count; i++)
            {
                string name = (devices[i].Name ?? "").ToLowerInvariant();
                if (name.Contains("vb-audio") || name.Contains("cable"))
                {
                    return i;
                }
            }
            return -1;
        }

        public static int ResolveDeviceId(List<WaveOutDeviceInfo> devices, string savedName)
        {
            if (devices == null || devices.Count == 0)
            {
                return -1;
            }
            if (!string.IsNullOrEmpty(savedName))
            {
                for (int i = 0; i < devices.Count; i++)
                {
                    if (string.Equals(devices[i].Name, savedName, StringComparison.OrdinalIgnoreCase))
                    {
                        return devices[i].DeviceId;
                    }
                }
                for (int i = 0; i < devices.Count; i++)
                {
                    if ((devices[i].Name ?? "").IndexOf(savedName, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return devices[i].DeviceId;
                    }
                }
            }
            int prefIdx = FindPreferredVirtualCableIndex(devices);
            if (prefIdx >= 0)
            {
                return devices[prefIdx].DeviceId;
            }
            return devices[0].DeviceId;
        }

        public bool Open(int deviceId, out string error)
        {
            error = null;
            lock (_lock)
            {
                if (_hWaveOut != IntPtr.Zero && _openedDeviceId == deviceId)
                {
                    return true;
                }
                CloseUnlocked(false);

                WAVEFORMATEX fmt = new WAVEFORMATEX();
                fmt.wFormatTag = WAVE_FORMAT_PCM;
                fmt.nChannels = 1;
                fmt.nSamplesPerSec = 16000;
                fmt.wBitsPerSample = 16;
                fmt.nBlockAlign = 2;
                fmt.nAvgBytesPerSec = 32000;
                fmt.cbSize = 0;

                IntPtr hwo;
                uint rc = waveOutOpen(out hwo, (uint)deviceId, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
                if (rc != MMSYSERR_NOERROR || hwo == IntPtr.Zero)
                {
                    error = string.Format("waveOutOpen 失败（设备 {0}，错误码 {1}）", deviceId, rc);
                    return false;
                }
                _hWaveOut = hwo;
                _openedDeviceId = deviceId;
                return true;
            }
        }

        public void WriteSamples(short[] pcm)
        {
            if (pcm == null || pcm.Length == 0)
            {
                return;
            }
            byte[] bytes = new byte[pcm.Length * 2];
            Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);

            lock (_lock)
            {
                if (_hWaveOut == IntPtr.Zero)
                {
                    return;
                }
                ReclaimCompletedUnlocked();

                // Guard against unbounded queue growth if device stalls.
                if (_pending.Count > 150)
                {
                    ReclaimCompletedUnlocked();
                    if (_pending.Count > 150)
                    {
                        return;
                    }
                }

                PendingBuffer pb = new PendingBuffer();
                pb.Data = bytes;
                pb.DataPin = GCHandle.Alloc(pb.Data, GCHandleType.Pinned);
                int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
                pb.HeaderPtr = Marshal.AllocHGlobal(hdrSize);

                WAVEHDR hdr = new WAVEHDR();
                hdr.lpData = pb.DataPin.AddrOfPinnedObject();
                hdr.dwBufferLength = (uint)pb.Data.Length;
                hdr.dwBytesRecorded = 0;
                hdr.dwUser = IntPtr.Zero;
                hdr.dwFlags = 0;
                hdr.dwLoops = 0;
                hdr.lpNext = IntPtr.Zero;
                hdr.reserved = IntPtr.Zero;

                Marshal.StructureToPtr(hdr, pb.HeaderPtr, false);
                uint prep = waveOutPrepareHeader(_hWaveOut, pb.HeaderPtr, (uint)hdrSize);
                if (prep != MMSYSERR_NOERROR)
                {
                    FreePendingBuffer(pb);
                    return;
                }
                uint wr = waveOutWrite(_hWaveOut, pb.HeaderPtr, (uint)hdrSize);
                if (wr != MMSYSERR_NOERROR)
                {
                    waveOutUnprepareHeader(_hWaveOut, pb.HeaderPtr, (uint)hdrSize);
                    FreePendingBuffer(pb);
                    return;
                }
                _pending.Add(pb);
            }
        }

        public void WriteTrailingSilence(int durationMs)
        {
            if (durationMs <= 0)
            {
                return;
            }
            int sampleCount = (16000 * durationMs) / 1000;
            short[] silence = new short[sampleCount];
            WriteSamples(silence);
        }

        public void ReclaimCompleted()
        {
            lock (_lock)
            {
                ReclaimCompletedUnlocked();
            }
        }

        private void ReclaimCompletedUnlocked()
        {
            if (_hWaveOut == IntPtr.Zero || _pending.Count == 0)
            {
                return;
            }
            uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                PendingBuffer pb = _pending[i];
                WAVEHDR hdr = (WAVEHDR)Marshal.PtrToStructure(pb.HeaderPtr, typeof(WAVEHDR));
                if ((hdr.dwFlags & WHDR_DONE) != 0)
                {
                    waveOutUnprepareHeader(_hWaveOut, pb.HeaderPtr, hdrSize);
                    FreePendingBuffer(pb);
                    _pending.RemoveAt(i);
                }
            }
        }

        private static void FreePendingBuffer(PendingBuffer pb)
        {
            if (pb.HeaderPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pb.HeaderPtr);
                pb.HeaderPtr = IntPtr.Zero;
            }
            if (pb.DataPin.IsAllocated)
            {
                pb.DataPin.Free();
            }
        }

        public void Close()
        {
            lock (_lock)
            {
                CloseUnlocked(true);
            }
        }

        private void CloseUnlocked(bool reset)
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                if (reset)
                {
                    try { waveOutReset(_hWaveOut); } catch { }
                }
                uint hdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
                for (int i = _pending.Count - 1; i >= 0; i--)
                {
                    PendingBuffer pb = _pending[i];
                    try { waveOutUnprepareHeader(_hWaveOut, pb.HeaderPtr, hdrSize); } catch { }
                    FreePendingBuffer(pb);
                }
                _pending.Clear();
                try { waveOutClose(_hWaveOut); } catch { }
                _hWaveOut = IntPtr.Zero;
                _openedDeviceId = -1;
            }
        }

        public void Dispose()
        {
            Close();
        }
    }
}
