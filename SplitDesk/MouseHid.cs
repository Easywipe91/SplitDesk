using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SplitDesk;

/// <summary>
/// Fragt den Akku der Razer Naga Pro direkt bei der Maus ab (HID-Feature-Bericht, 90 Byte + Berichtsnummer).
/// Das klappt auch neben Synapse. Es wird nur gelesen, nichts verstellt. Eine schlafende Maus antwortet nicht.
/// </summary>
internal static class MouseHid
{
    public const string Name = "Razer Naga Pro";

    // Kabel vor Funkempfänger: am Kabel antwortet nur noch die Kabelseite
    private static readonly string[] Ids = { "vid_1532&pid_008f", "vid_1532&pid_0090" };
    private const int ReportLength = 91;
    private const byte Transaction = 0x3F, PowerClass = 0x07, BatteryLevel = 0x80, ChargingState = 0x84;

    private static bool _tested;

    private static string? TestFile =>
        Program.TestMode && Environment.GetEnvironmentVariable("SPLITDESK_SYNAPSE_DIR") is { Length: > 0 } dir
            ? Path.Combine(dir, "mouse.txt")
            : null;

    /// <summary>Steuerkanäle der Maus bzw. ihres Empfängers (leer = nicht angeschlossen).</summary>
    public static List<string> Find()
    {
        if (Program.TestMode && !_tested)
        {
            // die echte Suche wenigstens einmal durchlaufen
            _tested = true;
            Log.Write($"TEST HID: {AllPaths().Count(p => FeatureLength(p) >= 0)} Geräte");
        }
        if (Program.TestMode)
            return TestFile is { } test && File.Exists(test) ? new List<string> { test } : new List<string>();
        var paths = AllPaths();
        return Ids.SelectMany(id => paths.Where(p => p.Contains(id, StringComparison.OrdinalIgnoreCase)))
            .Where(p => FeatureLength(p) == ReportLength).ToList();
    }

    /// <summary>Akkustand, oder null, wenn die Maus nicht antwortet (schläft, ist aus, Kanal belegt).</summary>
    public static (int Level, bool Charging)? Read(List<string> paths)
    {
        if (Program.TestMode)
        {
            // Test: „Rohwert Ladezustand“, leere Datei = Maus schläft
            var parts = paths.Count > 0 ? File.ReadAllText(paths[0]).Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
            return parts.Length == 2 ? (Percent(int.Parse(parts[0])), parts[1].Trim() == "1") : null;
        }
        foreach (var path in paths)
        {
            // 0 kommt kurz nach dem Aufwachen vor und ist kein echter Stand
            if (Ask(path, BatteryLevel) is not { } raw || raw == 0) continue;
            return (Percent(raw), Ask(path, ChargingState) == 1);
        }
        return null;
    }

    /// <summary>Abgerundet wie bei Synapse, damit die Anzeige nicht zwischen zwei Werten springt.</summary>
    private static int Percent(int raw) => Math.Clamp(raw * 100 / 255, 0, 100);

    private static byte? Ask(string path, byte command)
    {
        using var h = Open(path);
        if (h.IsInvalid) return null;
        var request = new byte[ReportLength];
        request[2] = Transaction;
        request[6] = 2; // Länge der Daten
        request[7] = PowerClass;
        request[8] = command;
        for (int i = 3; i <= 88; i++) request[89] ^= request[i];
        if (!HidD_SetFeature(h, request, ReportLength)) return null;
        for (int i = 0; i < 25; i++)
        {
            Thread.Sleep(20);
            var r = new byte[ReportLength];
            if (!HidD_GetFeature(h, r, ReportLength)) continue;
            // Antwort auf eine Anfrage von Synapse, oder unsere ist noch in Arbeit
            if (r[2] != Transaction || r[7] != PowerClass || r[8] != command || r[1] <= 1) continue;
            return r[1] == 2 ? r[10] : null;
        }
        return null;
    }

    // Zugriff 0 reicht für Feature-Berichte und sperrt niemanden aus
    private static SafeFileHandle Open(string path) => CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);

    private static int FeatureLength(string path)
    {
        using var h = Open(path);
        if (h.IsInvalid || !HidD_GetPreparsedData(h, out var data)) return 0;
        try
        {
            var caps = new byte[64];
            HidP_GetCaps(data, caps);
            return BitConverter.ToUInt16(caps, 8);
        }
        finally { HidD_FreePreparsedData(data); }
    }

    private static List<string> AllPaths()
    {
        var list = new List<string>();
        HidD_GetHidGuid(out var hid);
        var set = SetupDiGetClassDevs(ref hid, IntPtr.Zero, IntPtr.Zero, 0x12); // nur angeschlossene Geräte
        if (set == new IntPtr(-1)) return list;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref d)) break;
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out int need, IntPtr.Zero);
                if (need <= 0) continue;
                var buffer = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref d, buffer, need, out _, IntPtr.Zero)
                        && Marshal.PtrToStringUni(buffer + 4) is { } path)
                        list.Add(path);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    /// <summary>Zeit seit der letzten Eingabe mit Maus oder Tastatur.</summary>
    public static TimeSpan Idle()
    {
        var info = new LastInput { Size = Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref info)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time))
            : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public int Size; public uint Time; }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] private static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buffer, int length);
    [DllImport("hid.dll")] private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buffer, int length);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, byte[] caps);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, IntPtr enumerator, IntPtr window, int flags);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, ref Guid guid, int index, ref InterfaceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref InterfaceData data, IntPtr buffer, int size, out int needed, IntPtr info);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
