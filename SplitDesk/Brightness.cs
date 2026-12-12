using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Monitor-Helligkeit per DDC/CI (wie am Monitor-Menü, Wert 0x10). DDC-Befehle sind langsam
/// (bis ~100 ms) – deshalb läuft alles in einem eigenen Thread; beim Ziehen zählt nur der letzte Wert.
/// </summary>
internal static class Brightness
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }

    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMon, out uint count);
    [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMon, uint count, [Out] PhysicalMonitor[] monitors);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, PhysicalMonitor[] monitors);
    [DllImport("dxva2.dll")] private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, IntPtr type, out uint current, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetVCPFeature(IntPtr h, byte code, uint value);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point pt, uint flags);

    private const byte VcpBrightness = 0x10;

    private static readonly object Gate = new();
    private static PhysicalMonitor[]? _monitors;
    private static int _pending = -1;
    private static Thread? _worker;
    private static readonly AutoResetEvent Wake = new(false);

    /// <summary>null = noch nicht geprüft, false = Monitor kann kein DDC/CI.</summary>
    public static bool? Supported { get; private set; }
    /// <summary>Aktuelle Helligkeit 0…100 (zuletzt gelesen oder gesetzt).</summary>
    public static int Level { get; private set; } = -1;

    public static event Action? Changed;

    private static PhysicalMonitor[]? Monitors()
    {
        if (_monitors != null) return _monitors;
        var hMon = MonitorFromPoint(Point.Empty, 1 /*MONITOR_DEFAULTTOPRIMARY*/);
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint n) || n == 0) return null;
        var arr = new PhysicalMonitor[n];
        if (!GetPhysicalMonitorsFromHMONITOR(hMon, n, arr)) return null;
        return _monitors = arr;
    }

    /// <summary>Helligkeit lesen (im Hintergrund aufrufen).</summary>
    public static void Refresh()
    {
        lock (Gate)
        {
            try
            {
                var mons = Monitors();
                if (mons != null)
                    foreach (var m in mons)
                    {
                        if (!GetVCPFeatureAndVCPFeatureReply(m.Handle, VcpBrightness, IntPtr.Zero, out uint cur, out uint max) || max == 0) continue;
                        Level = (int)Math.Round(cur * 100.0 / max);
                        if (Supported != true) Log.Write($"Helligkeit per DDC/CI verfügbar ({m.Description}, {Level} %)");
                        Supported = true;
                        Changed?.Invoke();
                        return;
                    }
                if (Supported == null) Log.Write("Helligkeit: Monitor meldet kein DDC/CI (im Monitor-Menü aktivieren?)");
                Supported = false;
            }
            catch (Exception ex)
            {
                Supported = false;
                Log.Write("Helligkeit: " + ex.Message);
            }
        }
        Changed?.Invoke();
    }

    public static void RefreshAsync() => ThreadPool.QueueUserWorkItem(_ => Refresh());

    /// <summary>Helligkeit setzen (sofort zurück; der Monitor bekommt den letzten Wert im Hintergrund).</summary>
    public static void Set(int level)
    {
        level = Math.Clamp(level, 0, 100);
        Level = level;
        Interlocked.Exchange(ref _pending, level);
        if (_worker == null)
        {
            _worker = new Thread(Worker) { IsBackground = true, Name = "SplitDesk DDC" };
            _worker.Start();
        }
        Wake.Set();
    }

    private static void Worker()
    {
        while (true)
        {
            Wake.WaitOne();
            int level = Interlocked.Exchange(ref _pending, -1);
            if (level < 0) continue;
            lock (Gate)
            {
                try
                {
                    var mons = Monitors();
                    if (mons == null) continue;
                    foreach (var m in mons)
                    {
                        if (!GetVCPFeatureAndVCPFeatureReply(m.Handle, VcpBrightness, IntPtr.Zero, out _, out uint max) || max == 0) continue;
                        SetVCPFeature(m.Handle, VcpBrightness, (uint)Math.Round(level * max / 100.0));
                    }
                }
                catch { }
            }
        }
    }

    public static void Dispose()
    {
        lock (Gate)
        {
            if (_monitors != null) DestroyPhysicalMonitors((uint)_monitors.Length, _monitors);
            _monitors = null;
        }
    }
}
