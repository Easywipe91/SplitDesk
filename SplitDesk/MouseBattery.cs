using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>
/// Akkustand einer kabellosen Razer-Maus als eigenes Tray-Symbol. Gelesen wird nur das Protokoll von
/// Razer Synapse 4 – ein direkter USB-Zugriff kommt Synapse in die Quere.
/// </summary>
internal sealed class MouseBattery : IDisposable
{
    public const int Off = 0, Symbol = 1, SymbolWithNumber = 2;

    public sealed record State(string Name, int Level, bool Charging);

    private readonly Func<AppConfig> _cfg;
    private readonly Action _openSettings;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 30_000 };
    private readonly SynchronizationContext _ui;
    private NotifyIcon? _tray;
    private Icon? _icon;
    private State? _state;
    // je Protokolldatei: gelesene Länge und letzter Eintrag darin (nur im Hintergrund benutzt)
    private readonly Dictionary<string, (long Length, (string Time, State State)? Entry)> _files = new();
    private bool _busy, _disposed;

    public MouseBattery(Func<AppConfig> cfg, Action openSettings)
    {
        _cfg = cfg;
        _openSettings = openSettings;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _timer.Tick += (_, _) => Refresh();
        Apply();
    }

    /// <summary>Nach einer Änderung der Einstellungen.</summary>
    public void Apply()
    {
        if (_cfg().MouseBatteryStyle == Off)
        {
            _timer.Stop();
            _state = null;
            Hide();
            return;
        }
        _timer.Start();
        Show();
        Refresh();
    }

    private static string LogDir =>
        Program.TestMode && Environment.GetEnvironmentVariable("SPLITDESK_SYNAPSE_DIR") is { Length: > 0 } test
            ? test
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Razer", "RazerAppEngine", "User Data", "Logs");

    private static bool SynapseRunning()
    {
        if (Program.TestMode) return true;
        var found = Process.GetProcessesByName("RazerAppEngine");
        foreach (var p in found) p.Dispose();
        return found.Length > 0;
    }

    private async void Refresh()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var (running, state) = await Task.Run(() => SynapseRunning() ? (true, ReadLatest()) : (false, (State?)null));
            _ui.Post(_ =>
            {
                if (_disposed || _cfg().MouseBatteryStyle == Off) return;
                // nichts Neues gefunden: letzten Stand behalten, solange Synapse läuft
                var next = running ? state ?? _state : null;
                if (next is { Level: < 0 }) next = null; // Maus nicht (mehr) verbunden
                if (next == _state) return;
                if (next != null) Log.Write($"Akku: {next.Name} {next.Level} %{(next.Charging ? " (lädt)" : "")}");
                _state = next;
                Show();
            }, null);
        }
        catch (Exception ex)
        {
            Log.Write("Akkuanzeige: " + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Synapse schreibt reihum in mehrere Dateien, und Windows zeigt deren Änderungszeit verspätet an.
    /// Darum zählt der Zeitstempel im Eintrag, nicht die Datei.
    /// </summary>
    private State? ReadLatest()
    {
        if (!Directory.Exists(LogDir)) return null;
        (string Time, State State)? best = null;
        foreach (var path in Directory.GetFiles(LogDir, "systray_systrayv2*.log"))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!_files.TryGetValue(path, out var known) || known.Length != stream.Length)
                {
                    using var reader = new StreamReader(stream);
                    long length = stream.Length;
                    _files[path] = known = (length, Parse(reader.ReadToEnd()));
                }
                if (known.Entry is { } e && (best == null || string.CompareOrdinal(e.Time, best.Value.Time) > 0))
                    best = e;
            }
            catch (IOException)
            {
                // wird gerade ausgetauscht
            }
        }
        return best?.State;
    }

    /// <summary>Neuester vollständiger Eintrag „connectingDeviceData“ mit Zeitstempel.</summary>
    internal static (string Time, State State)? Parse(string log)
    {
        const string marker = "connectingDeviceData: ";
        for (int at = log.LastIndexOf(marker, StringComparison.Ordinal); at >= 0;
             at = at == 0 ? -1 : log.LastIndexOf(marker, at - 1, StringComparison.Ordinal))
        {
            int line = log.LastIndexOf('\n', at) + 1, start = at + marker.Length, end = log.IndexOf('\n', start);
            var time = log[line..at];
            time = time[..(time.IndexOf(']') + 1)];
            try
            {
                using var json = JsonDocument.Parse(log[start..(end < 0 ? log.Length : end)].Trim());
                State? mouse = null, other = null;
                bool placeholder = false;
                foreach (var d in json.RootElement.EnumerateArray())
                {
                    if (!d.TryGetProperty("hasBattery", out var has) || has.ValueKind != JsonValueKind.True) continue;
                    var power = d.GetProperty("powerStatus");
                    var status = power.GetProperty("chargingStatus").GetString();
                    int level = Math.Clamp(power.GetProperty("level").GetInt32(), 0, 100);
                    // Beim Start meldet Synapse kurz „off, 0 %“, bevor es die Maus gefragt hat
                    if (status == "off" && level == 0) { placeholder = true; continue; }
                    var state = new State(d.GetProperty("name").GetProperty("en").GetString() ?? "Razer", level, status == "Charging");
                    if (state.Name.Contains("Naga", StringComparison.OrdinalIgnoreCase)
                        || d.TryGetProperty("category", out var c) && c.ToString().Equals("MOUSE", StringComparison.OrdinalIgnoreCase))
                        mouse ??= state;
                    else
                        other ??= state;
                }
                if ((mouse ?? other) is { } found) return (time, found);
                // Liste ohne Akku-Gerät: die Maus ist gerade nicht verbunden
                if (!placeholder) return (time, new State("", -1, false));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                // halb geschriebene oder anders aufgebaute Zeile: den Eintrag davor nehmen
            }
        }
        return null;
    }

    private void Show()
    {
        if (_state is not { } s)
        {
            Hide();
            return;
        }
        if (_tray == null)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add(L.T("Einstellungen", "Settings"), null, (_, _) => _openSettings());
            _tray = new NotifyIcon { ContextMenuStrip = menu };
            _tray.DoubleClick += (_, _) => _openSettings();
        }
        var old = _icon;
        _icon = Draw(s, _cfg().MouseBatteryStyle == SymbolWithNumber, Math.Max(32, SystemInformation.SmallIconSize.Width), LightTaskbar());
        _tray.Icon = _icon;
        _tray.Text = $"{s.Name}: {s.Level} %" + (s.Charging ? L.T(" (lädt)", " (charging)") : "");
        _tray.Visible = true;
        old?.Dispose();
    }

    private void Hide()
    {
        _tray?.Dispose();
        _tray = null;
        _icon?.Dispose();
        _icon = null;
    }

    private bool LightTaskbar() => !_cfg().HideWindowsTaskbar &&
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static Icon Draw(State s, bool number, int size, bool light)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 32f, size / 32f);
            var ink = light ? Color.FromArgb(30, 30, 30) : Color.White;
            var color = s.Charging ? Color.FromArgb(0, 150, 255)
                : s.Level <= 20 ? Color.FromArgb(232, 60, 60)
                : s.Level <= 40 ? Color.FromArgb(230, 160, 0)
                : Color.FromArgb(46, 170, 80);
            var body = number ? new Rectangle(1, 5, 27, 22) : new Rectangle(2, 8, 25, 16);
            using var pen = new Pen(number ? color : ink, 2);
            using var cap = new SolidBrush(number ? color : ink);
            g.DrawRectangle(pen, body);
            g.FillRectangle(cap, body.Right + 1, 12, 3, 8);
            if (number)
            {
                var text = s.Level.ToString();
                using var font = new Font("Segoe UI", text.Length > 2 ? 13 : 19, FontStyle.Bold, GraphicsUnit.Pixel);
                using var brush = new SolidBrush(ink);
                using var center = new StringFormat(StringFormat.GenericTypographic)
                    { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(text, font, brush, new RectangleF(body.X - 2, body.Y + 1, body.Width + 4, body.Height), center);
            }
            else
            {
                using var fill = new SolidBrush(color);
                g.FillRectangle(fill, body.X + 3, body.Y + 3, Math.Max(2f, (body.Width - 6) * s.Level / 100f), body.Height - 6);
                if (s.Charging)
                {
                    var bolt = new PointF[] { new(17, 6), new(9, 18), new(14, 18), new(12, 27), new(21, 14), new(16, 14) };
                    using var white = new SolidBrush(Color.White);
                    using var edge = new Pen(Color.Black, 1);
                    g.FillPolygon(white, bolt);
                    g.DrawPolygon(edge, bolt);
                }
            }
        }
        var handle = bmp.GetHicon();
        try { using var tmp = Icon.FromHandle(handle); return (Icon)tmp.Clone(); }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        Hide();
    }
}
