using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace RemoteTalk
{
    public sealed class AudioMuteGuard : IDisposable
    {
        private const int eRender = 0;
        private const int eConsole = 0;
        private const int eMultimedia = 1;
        private const int CLSCTX_ALL = 23;
        private static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorCom
        {
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(
                ref Guid iid,
                int dwClsCtx,
                IntPtr pActivationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

            [PreserveSig]
            int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

            [PreserveSig]
            int GetState(out int pdwState);
        }

        [ComImport]
        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig]
            int GetAudioSessionControl(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr SessionControl);

            [PreserveSig]
            int GetSimpleAudioVolume(IntPtr AudioSessionGuid, uint StreamFlags, out ISimpleAudioVolume AudioVolume);

            [PreserveSig]
            int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
        }

        [ComImport]
        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig]
            int GetCount(out int SessionCount);

            [PreserveSig]
            int GetSession(int SessionIndex, out IAudioSessionControl Session);
        }

        [ComImport]
        [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            [PreserveSig]
            int GetState(out int pRetVal);

            [PreserveSig]
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetGroupingParam(out Guid pRetVal);

            [PreserveSig]
            int SetGroupingParam(ref Guid Override, ref Guid EventContext);

            [PreserveSig]
            int RegisterAudioSessionNotification(IntPtr NewNotifications);

            [PreserveSig]
            int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        }

        // Re-declare base IAudioSessionControl vtable slots before IAudioSessionControl2 slots.
        [ComImport]
        [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig]
            int GetState(out int pRetVal);

            [PreserveSig]
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetGroupingParam(out Guid pRetVal);

            [PreserveSig]
            int SetGroupingParam(ref Guid Override, ref Guid EventContext);

            [PreserveSig]
            int RegisterAudioSessionNotification(IntPtr NewNotifications);

            [PreserveSig]
            int UnregisterAudioSessionNotification(IntPtr NewNotifications);

            [PreserveSig]
            int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int GetProcessId(out uint pRetVal);

            [PreserveSig]
            int IsSystemSoundsSession();

            [PreserveSig]
            int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport]
        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig]
            int SetMasterVolume(float fLevel, ref Guid EventContext);

            [PreserveSig]
            int GetMasterVolume(out float pfLevel);

            [PreserveSig]
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid EventContext);

            [PreserveSig]
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        private readonly object _lock = new object();
        private readonly HashSet<uint> _protectedPids = new HashSet<uint>();
        private readonly uint _selfPid;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Timer _timer;
        private bool _enabled = true;
        private bool _guarding = false;
        private long _guardStartedMs = 0;
        private int _unmuteCount = 0;
        private bool _disposed = false;

        public Action<string> OnLog;

        public AudioMuteGuard(bool enabled)
        {
            _enabled = enabled;
            try
            {
                _selfPid = (uint)Process.GetCurrentProcess().Id;
            }
            catch
            {
                _selfPid = 0;
            }
        }

        public bool Enabled
        {
            get
            {
                lock (_lock)
                {
                    return _enabled;
                }
            }
            set
            {
                lock (_lock)
                {
                    _enabled = value;
                    if (!value)
                    {
                        StopTimerUnlocked();
                        _guarding = false;
                        _protectedPids.Clear();
                    }
                }
            }
        }

        public int UnmuteInterventions
        {
            get
            {
                lock (_lock)
                {
                    return _unmuteCount;
                }
            }
        }

        public void BeginGuard()
        {
            lock (_lock)
            {
                if (_disposed || !_enabled)
                {
                    return;
                }
                _protectedPids.Clear();
                SnapshotUnmutedPids(_protectedPids, _selfPid);
                _guarding = true;
                _guardStartedMs = _clock.ElapsedMilliseconds;
                _unmuteCount = 0;

                if (_timer == null)
                {
                    _timer = new Timer(OnGuardTick, null, 25, 25);
                }
                else
                {
                    _timer.Change(25, 25);
                }
            }
        }

        public void EndGuard()
        {
            HashSet<uint> pidsCopy = null;
            int interventions = 0;
            lock (_lock)
            {
                if (!_guarding)
                {
                    return;
                }
                _guarding = false;
                StopTimerUnlocked();
                pidsCopy = new HashSet<uint>(_protectedPids);
                interventions = _unmuteCount;
                _protectedPids.Clear();
            }

            if (pidsCopy != null && pidsCopy.Count > 0)
            {
                // Run one delayed final sweep so no late mute call leaves music silenced.
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        Thread.Sleep(120);
                        int extra = UnmuteProtectedPids(pidsCopy);
                        int total = interventions + extra;
                        if (total > 0)
                        {
                            EmitLog(string.Format("防静音守卫：已自动阻止并恢复 {0} 次音乐静音。", total));
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }

        private void OnGuardTick(object state)
        {
            HashSet<uint> pidsCopy;
            bool slowDown = false;
            lock (_lock)
            {
                if (_disposed || !_enabled || !_guarding || _protectedPids.Count == 0)
                {
                    return;
                }
                pidsCopy = new HashSet<uint>(_protectedPids);
                if (_clock.ElapsedMilliseconds - _guardStartedMs > 1200)
                {
                    slowDown = true;
                }
            }

            int fixedCount = UnmuteProtectedPids(pidsCopy);
            if (fixedCount > 0)
            {
                lock (_lock)
                {
                    _unmuteCount += fixedCount;
                }
            }

            if (slowDown)
            {
                lock (_lock)
                {
                    if (_guarding && _timer != null)
                    {
                        _timer.Change(120, 120);
                    }
                }
            }
        }

        private void StopTimerUnlocked()
        {
            if (_timer != null)
            {
                try
                {
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                }
                catch
                {
                }
            }
        }

        private void EmitLog(string msg)
        {
            Action<string> handler = OnLog;
            if (handler != null)
            {
                handler(msg);
            }
        }

        private static void SnapshotUnmutedPids(HashSet<uint> target, uint selfPid)
        {
            ForEachSession(delegate(uint pid, ISimpleAudioVolume vol)
            {
                if (pid == 0 || pid == selfPid || vol == null)
                {
                    return;
                }
                bool muted;
                if (vol.GetMute(out muted) == 0 && !muted)
                {
                    target.Add(pid);
                }
            });
        }

        private static int UnmuteProtectedPids(HashSet<uint> protectedPids)
        {
            int unmuted = 0;
            Guid ctx = Guid.Empty;
            ForEachSession(delegate(uint pid, ISimpleAudioVolume vol)
            {
                if (pid == 0 || vol == null || !protectedPids.Contains(pid))
                {
                    return;
                }
                bool muted;
                if (vol.GetMute(out muted) == 0 && muted)
                {
                    if (vol.SetMute(false, ref ctx) == 0)
                    {
                        unmuted++;
                    }
                }
            });
            return unmuted;
        }

        private delegate void SessionVisitor(uint pid, ISimpleAudioVolume vol);

        private static void ForEachSession(SessionVisitor visitor)
        {
            int[] roles = new int[] { eMultimedia, eConsole };
            HashSet<string> seenDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IMMDeviceEnumerator enumerator = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                for (int r = 0; r < roles.Length; r++)
                {
                    IMMDevice device = null;
                    try
                    {
                        if (enumerator.GetDefaultAudioEndpoint(eRender, roles[r], out device) != 0 || device == null)
                        {
                            continue;
                        }
                        string devId = "";
                        device.GetId(out devId);
                        if (!string.IsNullOrEmpty(devId) && seenDevices.Contains(devId))
                        {
                            continue;
                        }
                        if (!string.IsNullOrEmpty(devId))
                        {
                            seenDevices.Add(devId);
                        }

                        object mgrObj;
                        Guid iid = IID_IAudioSessionManager2;
                        if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out mgrObj) != 0 || mgrObj == null)
                        {
                            continue;
                        }
                        IAudioSessionManager2 mgr = (IAudioSessionManager2)mgrObj;
                        IAudioSessionEnumerator sessEnum = null;
                        try
                        {
                            if (mgr.GetSessionEnumerator(out sessEnum) != 0 || sessEnum == null)
                            {
                                continue;
                            }
                            int count = 0;
                            sessEnum.GetCount(out count);
                            for (int i = 0; i < count; i++)
                            {
                                IAudioSessionControl ctrl = null;
                                try
                                {
                                    if (sessEnum.GetSession(i, out ctrl) != 0 || ctrl == null)
                                    {
                                        continue;
                                    }
                                    IAudioSessionControl2 ctrl2 = ctrl as IAudioSessionControl2;
                                    ISimpleAudioVolume vol = ctrl as ISimpleAudioVolume;
                                    uint pid = 0;
                                    if (ctrl2 != null && ctrl2.GetProcessId(out pid) == 0 && vol != null)
                                    {
                                        visitor(pid, vol);
                                    }
                                }
                                finally
                                {
                                    ReleaseCom(ctrl);
                                }
                            }
                        }
                        finally
                        {
                            ReleaseCom(sessEnum);
                            ReleaseCom(mgr);
                        }
                    }
                    finally
                    {
                        ReleaseCom(device);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseCom(enumerator);
            }
        }

        private static void ReleaseCom(object obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try
                {
                    Marshal.ReleaseComObject(obj);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                _guarding = false;
                if (_timer != null)
                {
                    _timer.Dispose();
                    _timer = null;
                }
                _protectedPids.Clear();
            }
        }
    }
}
