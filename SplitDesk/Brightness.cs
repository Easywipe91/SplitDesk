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

    /// <summary>Verbindung zum Monitor verwerfen – nach Standby oder Monitorwechsel gilt die alte nicht mehr.</summary>
    private static void Reset()
    {
        if (_monitors != null)
            try { DestroyPhysicalMonitors((uint)_monitors.Length, _monitors); } catch { }
        _monitors = null;
    }

    private static bool TryRead()
    {
        var mons = Monitors();
        if (mons == null) return false;
        foreach (var m in mons)
        {
            if (!GetVCPFeatureAndVCPFeatureReply(m.Handle, VcpBrightness, IntPtr.Zero, out uint cur, out uint max) || max == 0) continue;
            Level = (int)Math.Round(cur * 100.0 / max);
            if (Supported != true) Log.Write($"Helligkeit per DDC/CI verfügbar ({m.Description}, {Level} %)");
            Supported = true;
            return true;
        }
        return false;
    }

    private static bool TryWrite(int level)
    {
        var mons = Monitors();
        if (mons == null) return false;
        bool ok = false;
        foreach (var m in mons)
        {
            if (!GetVCPFeatureAndVCPFeatureReply(m.Handle, VcpBrightness, IntPtr.Zero, out _, out uint max) || max == 0) continue;
            ok |= SetVCPFeature(m.Handle, VcpBrightness, (uint)Math.Round(level * max / 100.0));
        }
        return ok;
    }

    /// <summary>Helligkeit lesen (im Hintergrund aufrufen).</summary>
    public static void Refresh()
    {
        lock (Gate)
        {
            try
            {
                bool ok = TryRead();
                if (!ok)
                {
                    Reset(); // mit frischer Verbindung noch einmal
                    ok = TryRead();
                }
                if (!ok && Supported != true)
                {
                    if (Supported == null) Log.Write("Helligkeit: Monitor meldet kein DDC/CI (im Monitor-Menü aktivieren?)");
                    Supported = false;
                }
                // Hat es schon einmal funktioniert, bleibt das Symbol: der Monitor schläft oder wacht gerade auf
                else if (!ok) Log.WriteLimited("ddc", "Helligkeit: Monitor antwortet gerade nicht", 600);
            }
            catch (Exception ex)
            {
                if (Supported != true) Supported = false;
                Log.WriteLimited("ddc", "Helligkeit: " + ex.Message, 600);
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Nach Standby oder Monitorwechsel: Verbindung nach kurzer Wartezeit neu aufbauen.</summary>
    public static void ReconnectSoon() => _ = Task.Run(async () =>
    {
        await Task.Delay(5000); // Monitor braucht nach dem Aufwachen einen Moment
        lock (Gate) Reset();
        Refresh();
    });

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
                    if (TryWrite(level)) continue;
                    Reset();
                    if (!TryWrite(level)) Log.WriteLimited("ddc-set", "Helligkeit setzen: Monitor antwortet nicht", 600);
                }
                catch { }
            }
        }
    }
}
