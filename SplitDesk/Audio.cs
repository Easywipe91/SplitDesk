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

    private static IMMDeviceEnumerator? Enumerator()
    {
        try { return (IMMDeviceEnumerator)new MMDeviceEnumeratorCom(); }
        catch { return null; }
    }

    private static IAudioEndpointVolume? DefaultVolume()
    {
        try
        {
            var en = Enumerator();
            if (en == null || en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var dev) != 0 || dev == null)
                return null;
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out var obj) != 0) return null;
            return obj as IAudioEndpointVolume;
        }
        catch { return null; }
    }

    /// <summary>Lautstärke 0…1 und Stumm; null wenn kein Ausgabegerät.</summary>
    public static (float level, bool muted)? Get()
    {
        try
        {
            var v = DefaultVolume();
            if (v == null) return null;
            v.GetMasterVolumeLevelScalar(out float level);
            v.GetMute(out bool muted);
            return (level, muted);
        }
        catch { return null; }
    }

    public static void SetLevel(float level)
    {
        try
        {
            var v = DefaultVolume();
            if (v == null) return;
            v.SetMasterVolumeLevelScalar(Math.Clamp(level, 0f, 1f), ref _ctx);
            if (level > 0) v.SetMute(false, ref _ctx);
        }
        catch { }
    }

    public static void ToggleMute()
    {
        try
        {
            var v = DefaultVolume();
            if (v == null) return;
            v.GetMute(out bool m);
            v.SetMute(!m, ref _ctx);
        }
        catch { }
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
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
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
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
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
