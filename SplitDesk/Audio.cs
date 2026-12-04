using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Lautstärke und Ausgabegeräte über die Windows Core Audio API.
/// Alle Aufrufe fangen Fehler ab – fehlt ein Gerät, passiert einfach nichts.
/// </summary>
internal static class Audio
{
    public sealed record Device(string Id, string Name, bool IsDefault);

    private static Guid _ctx = Guid.NewGuid();

    // Windows meldet Änderungen selbst (Lautstärke, Stumm, anderes Standardgerät) –
    // dadurch muss nicht ständig nachgefragt werden. Alles hier läuft auf dem UI-Thread,
    // nur die Rückrufe kommen von Windows-Threads und setzen lediglich Felder.
    private static IMMDeviceEnumerator? _enum;
    private static IAudioEndpointVolume? _vol;
    private static readonly VolumeCallback _volCb = new();
    private static readonly DeviceCallback _devCb = new();
    private static bool _started, _deviceRegistered;
    private static volatile bool _reattach = true;
    private static float _level;
    private static bool _muted, _hasDevice;

    /// <summary>Lautstärke/Stumm/Gerät hat sich geändert (Aufruf aus beliebigem Thread).</summary>
    public static event Action? Changed;

    private static IMMDeviceEnumerator? Enumerator()
    {
        if (_enum != null) return _enum;
        try { _enum = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom(); }
        catch { _enum = null; }
        return _enum;
    }

    /// <summary>Am Standard-Ausgabegerät anmelden (beim ersten Zugriff und nach einem Gerätewechsel).</summary>
    private static void Attach()
    {
        _reattach = false;
        try
        {
            if (_vol != null)
            {
                try { _vol.UnregisterControlChangeNotify(_volCb); } catch { }
                _vol = null;
            }
            var en = Enumerator();
            if (en == null) { _hasDevice = false; return; }
            if (!_deviceRegistered)
                _deviceRegistered = en.RegisterEndpointNotificationCallback(_devCb) == 0;

            if (en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var dev) != 0 || dev == null)
            {
                _hasDevice = false;
                return;
            }
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out var obj) != 0 || obj is not IAudioEndpointVolume v)
            {
                _hasDevice = false;
                return;
            }
            _vol = v;
            v.GetMasterVolumeLevelScalar(out _level);
            v.GetMute(out _muted);
            _hasDevice = true;
            v.RegisterControlChangeNotify(_volCb);
        }
        catch (Exception ex)
        {
            _hasDevice = false;
            Log.Write("Lautstärke: " + ex.Message);
        }
    }

    private static IAudioEndpointVolume? Vol()
    {
        if (!_started || _reattach) { _started = true; Attach(); }
        return _vol;
    }

    /// <summary>Lautstärke 0…1 und Stumm; null wenn kein Ausgabegerät. Billig – liest nur den gemerkten Stand.</summary>
    public static (float level, bool muted)? Get()
    {
        Vol();
        return _hasDevice ? (_level, _muted) : null;
    }

    public static void SetLevel(float level)
    {
        try
        {
            var v = Vol();
            if (v == null) return;
            level = Math.Clamp(level, 0f, 1f);
            v.SetMasterVolumeLevelScalar(level, ref _ctx);
            if (level > 0) v.SetMute(false, ref _ctx);
            _level = level;
            if (level > 0) _muted = false;
        }
        catch { }
    }

    public static void ToggleMute()
    {
        try
        {
            var v = Vol();
            if (v == null) return;
            _muted = !_muted;
            v.SetMute(_muted, ref _ctx);
        }
        catch { }
    }

    [ComVisible(true)]
    private sealed class VolumeCallback : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr data)
        {
            try
            {
                // AUDIO_VOLUME_NOTIFICATION_DATA: Guid (16), BOOL bMuted (4), float fMasterVolume (4)
                _muted = Marshal.ReadInt32(data, 16) != 0;
                _level = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, 20));
                Changed?.Invoke();
            }
            catch { }
            return 0;
        }
    }

    [ComVisible(true)]
    private sealed class DeviceCallback : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string id, int state) => Flag();
        public int OnDeviceAdded(string id) => 0;
        public int OnDeviceRemoved(string id) => Flag();
        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? id) =>
            flow == EDataFlow.Render && role == ERole.Multimedia ? Flag() : 0;
        public int OnPropertyValueChanged(string id, PropertyKey key) => 0;

        private static int Flag()
        {
            _reattach = true; // neu anmelden passiert beim nächsten Zugriff auf dem UI-Thread
            Changed?.Invoke();
            return 0;
        }
    }

    // ---------------- Lautstärke pro App (wie der Windows-Lautstärkemixer) ----------------

    public sealed record AppVolume(int Pid, string Name, string? ExePath, float Level, bool Muted);

    /// <summary>Alle Audio-Sitzungen des Standardgeräts, eine Zeile pro Programm.</summary>
    public static List<AppVolume> Apps()
    {
        var list = new List<AppVolume>();
        foreach (var (pid, sv) in Sessions())
        {
            if (list.Any(a => a.Pid == pid)) continue; // mehrere Sitzungen eines Programms → eine Zeile
            try
            {
                sv.GetMasterVolume(out float level);
                sv.GetMute(out bool muted);
                string? path = pid == 0 ? null : Win.ProcessPath((uint)pid);
                list.Add(new AppVolume(pid, AppName(pid, path), path, level, muted));
            }
            catch { }
        }
        return list.OrderBy(a => a.Pid == 0).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static void SetAppLevel(int pid, float level)
    {
        level = Math.Clamp(level, 0f, 1f);
        foreach (var (p, sv) in Sessions())
        {
            if (p != pid) continue;
            try
            {
                sv.SetMasterVolume(level, ref _ctx);
                if (level > 0) sv.SetMute(false, ref _ctx);
            }
            catch { }
        }
    }

    public static void SetAppMute(int pid, bool mute)
    {
        foreach (var (p, sv) in Sessions())
            if (p == pid) try { sv.SetMute(mute, ref _ctx); } catch { }
    }

    private static string AppName(int pid, string? path)
    {
        if (pid == 0) return L.T("Systemsounds", "System sounds");
        try
        {
            if (path != null)
            {
                var desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 40) return desc.Trim();
                return Path.GetFileNameWithoutExtension(path);
            }
            return System.Diagnostics.Process.GetProcessById(pid).ProcessName;
        }
        catch { return $"PID {pid}"; }
    }

    /// <summary>Aktive Sitzungen (Prozess-ID, Lautstärke-Schnittstelle) des Standard-Ausgabegeräts.</summary>
    private static List<(int pid, ISimpleAudioVolume vol)> Sessions()
    {
        var result = new List<(int, ISimpleAudioVolume)>();
        try
        {
            var en = Enumerator();
            if (en == null || en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var dev) != 0 || dev == null)
                return result;
            var iid = typeof(IAudioSessionManager2).GUID;
            if (dev.Activate(ref iid, 23, IntPtr.Zero, out var obj) != 0 || obj is not IAudioSessionManager2 mgr) return result;
            if (mgr.GetSessionEnumerator(out var sessions) != 0 || sessions == null) return result;
            sessions.GetCount(out int n);
            for (int i = 0; i < n; i++)
            {
                if (sessions.GetSession(i, out var o) != 0 || o is not IAudioSessionControl2 ctl) continue;
                ctl.GetState(out int state);
                if (state == 2) continue; // abgelaufen
                ctl.GetProcessId(out uint pid);
                bool system = ctl.IsSystemSoundsSession() == 0;
                if (o is ISimpleAudioVolume sv) result.Add((system ? 0 : (int)pid, sv));
            }
        }
        catch (Exception ex)
        {
            Log.Write("App-Lautstärken: " + ex.Message);
        }
        return result;
    }

    /// <summary>Mausrad über dem Lautsprecher: in 2-%-Schritten wie bei Windows.</summary>
    public static void Step(int notches)
    {
        if (Get() is not { } s) return;
        SetLevel((float)Math.Round(s.level * 50 + notches) / 50f);
    }

    /// <summary>Symbol passend zur Lautstärke (Segoe MDL2/Fluent).</summary>
    public static string Glyph((float level, bool muted)? s)
    {
        if (s is not { } v) return "";
        if (v.muted || v.level <= 0.001f) return "";
        return v.level < 0.34f ? "" : v.level < 0.67f ? "" : "";
    }

    /// <summary>Aktive Ausgabegeräte (Lautsprecher, Kopfhörer, Audio-Interface …).</summary>
    public static List<Device> Outputs()
    {
        var list = new List<Device>();
        try
        {
            var en = Enumerator();
            if (en == null) return list;
            string? defId = null;
            if (en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var def) == 0 && def != null)
                def.GetId(out defId);
            if (en.EnumAudioEndpoints(EDataFlow.Render, 1 /*DEVICE_STATE_ACTIVE*/, out var col) != 0 || col == null) return list;
            col.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                if (col.Item(i, out var dev) != 0 || dev == null) continue;
                dev.GetId(out var id);
                list.Add(new Device(id, FriendlyName(dev) ?? id, id == defId));
            }
        }
        catch { }
        return list.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Gerät als Standard für alle Rollen setzen (wie in den Windows-Soundeinstellungen).</summary>
    public static bool SetDefault(string id)
    {
        try
        {
            var pc = (IPolicyConfig)new PolicyConfigCom();
            foreach (var role in new[] { ERole.Console, ERole.Multimedia, ERole.Communications })
                pc.SetDefaultEndpoint(id, role);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Ausgabegerät wechseln fehlgeschlagen: " + ex.Message);
            return false;
        }
    }

    private static string? FriendlyName(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(0 /*STGM_READ*/, out var store) != 0 || store == null) return null;
            var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try { return pv.vt == 31 /*VT_LPWSTR*/ ? Marshal.PtrToStringUni(pv.p) : null; }
            finally { PropVariantClear(ref pv); }
        }
        catch { return null; }
    }

    // ---------------- COM-Schnittstellen ----------------

    private enum EDataFlow { Render = 0, Capture = 1, All = 2 }
    private enum ERole { Console = 0, Multimedia = 1, Communications = 2 }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr p;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pv);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow flow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow flow, ERole role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore? store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr data);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, int state);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDefaultDeviceChanged(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.LPWStr)] string? id);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr guid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessions);
        [PreserveSig] int RegisterSessionNotification(IntPtr n);
        [PreserveSig] int UnregisterSessionNotification(IntPtr n);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr n);
        [PreserveSig] int UnregisterDuckNotification(IntPtr n);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object? session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr ctx);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr ctx);
        [PreserveSig] int GetGroupingParam(out Guid g);
        [PreserveSig] int SetGroupingParam(IntPtr g, IntPtr ctx);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    /// <summary>Undokumentiert, aber seit Windows 7 stabil – damit wechseln auch die Windows-Soundeinstellungen das Gerät.</summary>
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetPropertyValue(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
