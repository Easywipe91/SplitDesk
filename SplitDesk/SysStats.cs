using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace SplitDesk;

/// <summary>
/// CPU-/GPU-Auslastung, Temperaturen und RAM für die Anzeige neben der Uhr.
/// Auslastung, RAM und GPU-Temperatur kommen direkt von Windows; die CPU-Temperatur aus HWiNFO
/// (Shared Memory), weil Windows sie für Ryzen-CPUs nicht herausgibt.
/// </summary>
internal static class SysStats
{
    public static float? CpuLoad { get; private set; }
    public static float? CpuTemp { get; private set; }
    public static float? GpuLoad { get; private set; }
    public static float? GpuTemp { get; private set; }
    public static int? RamLoad { get; private set; }
    public static string GpuTempSource { get; private set; } = "";
    public static bool HwInfoFound { get; private set; }

    private static long _lastIdle, _lastTotal;
    private static IntPtr _pdhQuery, _gpuCounter;
    private static bool _pdhFailed;
    private static uint _adapter;
    private static string _luid = "";
    private static bool _adapterChecked;

    /// <summary>HWiNFO-Sensoren mit „Report value in Gadget“ (Name → roher Wert + Einheit).</summary>
    public static Dictionary<string, (double raw, string unit)> HwSensors { get; private set; } = new();

    /// <summary>Regelmäßig aufrufen.</summary>
    /// <summary>Im Spiel: teure GPU-Abfragen (Windows-Zähler, D3DKMT) auslassen – sie können Frame-Drops verursachen.</summary>
    public static volatile bool Light;

    public static void Sample()
    {
        SampleCpu();
        SampleRam();
        if (!Light) SampleGpu();
        SampleHwRegistry();
        if (CpuTemp == null || !HwRegistryFound) SampleHwInfo();
    }

    // ---------------- HWiNFO über die Registry ----------------
    // HWiNFO schreibt Sensoren mit „Report value in Gadget“ nach HKCU\Software\HWiNFO64\VSB
    // (LabelN, ValueN, ValueRawN) – so liest es auch das Stream-Deck-Plugin „HWiNFO Reader“.

    public static bool HwRegistryFound { get; private set; }

    private static readonly string[] CpuTempNames =
        { "CPU (Tctl/Tdie)", "CPU Die (average)", "CPU Package", "CPU (Tctl)", "CPU (Tdie)", "CPU CCD1 (Tdie)", "CPU" };

    private static void SampleHwRegistry()
    {
        var map = new Dictionary<string, (double, string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\HWiNFO64\VSB");
            if (key != null)
            {
                foreach (var name in key.GetValueNames())
                {
                    if (!name.StartsWith("Label", StringComparison.Ordinal)) continue;
                    var idx = name[5..];
                    var label = key.GetValue(name) as string;
                    var rawText = key.GetValue("ValueRaw" + idx)?.ToString();
                    var shown = key.GetValue("Value" + idx)?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(label) || rawText == null) continue;
                    if (!double.TryParse(rawText.Replace(',', '.'), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var raw)) continue;
                    // Einheit aus dem angezeigten Wert („54 °C“, „35 %“, „120 W“); HWiNFO schreibt ° teils kaputt
                    var unit = new string(shown.SkipWhile(c => char.IsDigit(c) || c is '.' or ',' or '-' or ' ').ToArray())
                        .Replace("\uFFFD", "°").Trim();
                    map.TryAdd(label.Trim(), (raw, unit));
                }
            }
        }
        catch { }
        HwSensors = map;
        bool found = map.Count > 0;
        if (found != HwRegistryFound) Log.Write(found ? $"Systemanzeige: HWiNFO-Gadget-Werte gefunden ({map.Count})" : "Systemanzeige: keine HWiNFO-Gadget-Werte");
        HwRegistryFound = found;

        foreach (var n in CpuTempNames)
            if (map.TryGetValue(n, out var v) && (v.Item2.Contains('°') || v.Item2.EndsWith("C")))
            {
                CpuTemp = (float)v.Item1;
                return;
            }
    }

    /// <summary>Text und (für die Farbe) Temperatur eines Werts der Systemanzeige.</summary>
    public static (string text, float? temp) Format(string key)
    {
        switch (key)
        {
            case "": return ("", null);
            case "cpu.load": return (CpuLoad is { } c ? $"{c:0}%" : "–", null);
            case "gpu.load": return (GpuLoad is { } g ? $"{g:0}%" : "–", null);
            case "ram.load": return (RamLoad is { } r ? $"{r}%" : "–", null);
            case "cpu.temp": return (CpuTemp is { } ct ? $"{ct:0}°" : "–", CpuTemp);
            case "gpu.temp": return (GpuTemp is { } gt ? $"{gt:0}°" : "–", GpuTemp);
        }
        if (key.StartsWith("hw:") && HwSensors.TryGetValue(key[3..], out var hw))
        {
            bool isTemp = hw.unit.Contains('°');
            string unit = isTemp ? "°" : hw.unit == "%" ? "%" : hw.unit.Length > 0 ? " " + hw.unit : "";
            string num = Math.Abs(hw.raw) >= 100 || isTemp || hw.unit == "%" ? $"{hw.raw:0}" : $"{hw.raw:0.#}";
            return (num + unit, isTemp ? (float)hw.raw : null);
        }
        return ("–", null);
    }

    /// <summary>Auswahl für die Einstellungen: eingebaute Werte + alle HWiNFO-Gadget-Sensoren.</summary>
    public static List<(string key, string name)> Choices()
    {
        if (HwSensors.Count == 0) SampleHwRegistry();
        var list = new List<(string, string)>
        {
            ("", L.T("(leer)", "(empty)")),
            ("cpu.load", L.T("CPU-Auslastung", "CPU load")),
            ("cpu.temp", L.T("CPU-Temperatur (HWiNFO)", "CPU temperature (HWiNFO)")),
            ("gpu.load", L.T("GPU-Auslastung", "GPU load")),
            ("gpu.temp", L.T("GPU-Temperatur", "GPU temperature")),
            ("ram.load", L.T("RAM-Auslastung", "RAM usage")),
        };
        foreach (var (name, v) in HwSensors.OrderBy(k => k.Key, StringComparer.CurrentCultureIgnoreCase))
            list.Add(("hw:" + name, $"HWiNFO: {name} ({v.unit})"));
        return list;
    }

    // ---------------- CPU-Auslastung ----------------

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private static void SampleCpu()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return;
        long total = kernel + user; // Kernel enthält die Leerlaufzeit
        if (_lastTotal != 0 && total > _lastTotal)
            CpuLoad = Math.Clamp(100f * (1f - (idle - _lastIdle) / (float)(total - _lastTotal)), 0f, 100f);
        _lastIdle = idle;
        _lastTotal = total;
    }

    // ---------------- RAM ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemStatus status);

    private static void SampleRam()
    {
        var m = new MemStatus { Length = (uint)Marshal.SizeOf<MemStatus>() };
        if (GlobalMemoryStatusEx(ref m)) RamLoad = (int)m.MemoryLoad;
    }

    // ---------------- GPU: Auslastung (Leistungsindikatoren) + Temperatur (wie der Task-Manager) ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo { public uint Handle; public uint LuidLow; public int LuidHigh; public uint Sources; public int Precise; }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters2 { public uint Count; public IntPtr Adapters; }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo { public uint Adapter; public int Type; public IntPtr Data; public uint Size; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SegmentSize { public ulong Dedicated, DedicatedSystem, SharedSystem; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerfData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PCIEBandwidth;
        public uint FanRPM, Power, Temperature; // Temperatur in Zehntel-°C
        public byte PowerStateOverride;
    }

    [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 e);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo q);

    private const int KMTQAITYPE_GETSEGMENTSIZE = 3, KMTQAITYPE_ADAPTERPERFDATA = 62;

    private static bool Query<T>(uint adapter, int type, ref T data) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(data, buf, false);
            var q = new QueryAdapterInfo { Adapter = adapter, Type = type, Data = buf, Size = (uint)size };
            if (D3DKMTQueryAdapterInfo(ref q) != 0) return false;
            data = Marshal.PtrToStructure<T>(buf);
            return true;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>Die Grafikkarte mit dem meisten eigenen Speicher (also die RX, nicht die Grafik im Prozessor).</summary>
    private static void FindAdapter()
    {
        _adapterChecked = true;
        try
        {
            var e = new EnumAdapters2();
            if (D3DKMTEnumAdapters2(ref e) != 0 || e.Count == 0) return;
            int sz = Marshal.SizeOf<AdapterInfo>();
            e.Adapters = Marshal.AllocHGlobal(sz * (int)e.Count);
            try
            {
                if (D3DKMTEnumAdapters2(ref e) != 0) return;
                ulong best = 0;
                for (int i = 0; i < e.Count; i++)
                {
                    var a = Marshal.PtrToStructure<AdapterInfo>(e.Adapters + i * sz);
                    var seg = new SegmentSize();
                    if (!Query(a.Handle, KMTQAITYPE_GETSEGMENTSIZE, ref seg) || seg.Dedicated <= best) continue;
                    best = seg.Dedicated;
                    _adapter = a.Handle;
                    _luid = $"luid_0x{a.LuidHigh:X8}_0x{a.LuidLow:X8}";
                }
                Log.Write($"Systemanzeige: Grafikkarte {_luid} ({best / 1024 / 1024} MB)");
            }
            finally { Marshal.FreeHGlobal(e.Adapters); }
        }
        catch (Exception ex)
        {
            Log.Write("Systemanzeige – Grafikkarte: " + ex.Message);
        }
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);

    private const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000;
    private const int PDH_MORE_DATA = unchecked((int)0x800007D2);

    private static void SampleGpu()
    {
        if (!_adapterChecked) FindAdapter();

        // Temperatur
        if (_adapter != 0)
        {
            var perf = new PerfData();
            if (Query(_adapter, KMTQAITYPE_ADAPTERPERFDATA, ref perf) && perf.Temperature > 0)
            {
                GpuTemp = perf.Temperature / 10f;
                GpuTempSource = "Windows";
            }
        }

        // Auslastung: Summe der 3D-Engines dieser Karte (wie der Task-Manager)
        if (_pdhFailed || _luid.Length == 0) return;
        try
        {
            if (_pdhQuery == IntPtr.Zero)
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out _pdhQuery) != 0 ||
                    PdhAddEnglishCounterW(_pdhQuery, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out _gpuCounter) != 0)
                {
                    _pdhFailed = true;
                    return;
                }
            }
            if (PdhCollectQueryData(_pdhQuery) != 0) return;
            uint size = 0;
            int r = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out uint count, IntPtr.Zero);
            if (r != PDH_MORE_DATA || size == 0) return;
            var buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, buf) != 0) return;
                double sum = 0;
                for (int i = 0; i < count; i++)
                {
                    var item = buf + i * 24; // { WCHAR* name; { DWORD status; double value } }
                    var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                    if (Marshal.ReadInt32(item, 8) != 0) continue; // Status nicht gültig
                    if (!name.Contains(_luid, StringComparison.OrdinalIgnoreCase)) continue;
                    sum += BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                }
                GpuLoad = (float)Math.Clamp(sum, 0, 100);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch (Exception ex)
        {
            _pdhFailed = true;
            Log.Write("Systemanzeige – GPU-Auslastung: " + ex.Message);
        }
    }

    // ---------------- HWiNFO (Shared Memory) ----------------

    private static int _hwSkip;

    private static void SampleHwInfo()
    {
        // Läuft HWiNFO nicht, nur alle 10 Sekunden nachschauen
        if (!HwInfoFound && _hwSkip-- > 0) return;
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read);
            using var v = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            uint offReading = v.ReadUInt32(32), sizeReading = v.ReadUInt32(36), numReading = v.ReadUInt32(40);
            if (numReading == 0 || sizeReading < 300) { CpuTemp = null; return; }

            // bevorzugte Sensoren, in dieser Reihenfolge
            string[] cpuNames = { "CPU (Tctl/Tdie)", "CPU Die (average)", "CPU Package", "CPU (Tctl)", "CPU (Tdie)", "CPU CCD1 (Tdie)" };
            string[] gpuNames = { "GPU Temperature", "GPU Hot Spot Temperature" };
            int bestCpu = int.MaxValue, bestGpu = int.MaxValue;
            float? cpu = null, gpu = null;
            var label = new byte[128];
            for (uint i = 0; i < numReading; i++)
            {
                long at = offReading + (long)i * sizeReading;
                if (v.ReadUInt32(at) != 1) continue; // 1 = Temperatur
                v.ReadArray(at + 12, label, 0, 128);
                int end = Array.IndexOf(label, (byte)0);
                var name = Encoding.UTF8.GetString(label, 0, end < 0 ? 128 : end);
                double value = v.ReadDouble(at + 284);
                int ci = Array.IndexOf(cpuNames, name);
                if (ci >= 0 && ci < bestCpu) { bestCpu = ci; cpu = (float)value; }
                int gi = Array.IndexOf(gpuNames, name);
                if (gi >= 0 && gi < bestGpu) { bestGpu = gi; gpu = (float)value; }
            }
            CpuTemp = cpu;
            if (GpuTempSource != "Windows" && gpu != null)
            {
                GpuTemp = gpu;
                GpuTempSource = "HWiNFO";
            }
            if (!HwInfoFound) Log.Write("Systemanzeige: HWiNFO gefunden");
            HwInfoFound = true;
        }
        catch
        {
            if (HwInfoFound) Log.Write("Systemanzeige: HWiNFO nicht mehr erreichbar");
            HwInfoFound = false;
            CpuTemp = null;
            _hwSkip = 10;
        }
    }
}
