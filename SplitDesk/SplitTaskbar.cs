using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Net.NetworkInformation;
using MsNotifyIcon = ManagedShell.WindowsTray.NotifyIcon;

namespace SplitDesk;

/// <summary>
/// Eigene Taskleiste im Windows-11-Stil für eine Monitorhälfte: durchsichtig (Acrylic),
/// angeheftete Apps, Gruppierung, Vorschaubilder, Tray-Symbole mit Pfeil und Uhr.
/// </summary>
internal sealed class SplitTaskbar : Form
{
    private sealed class Group
    {
        public string Key = "";
        public PinInfo? Pin;
        public string? ExePath;
        public string? Aumid;
        public string Name = "";
        public Bitmap? Icon;
        public bool IconTried;
        public bool IconFallback; // nur das leere Standard-Symbol gefunden – später nochmal versuchen
        public DateTime IconRetryAt = DateTime.MaxValue;
        public readonly List<IntPtr> Windows = new();
        public Rectangle Bounds;
    }

    private enum Part { None, Start, Group, Chevron, Tray, System, Clock, Desktop, Stats, Drives, Self, Battery }

    private readonly record struct Hit(Part Part, Group? Group = null, MsNotifyIcon? Tray = null);

    private readonly Func<AppConfig> _cfg;
    private readonly TrayHost _tray;
    private readonly ThumbnailPopup _thumbs = new();
    private readonly TrayFlyout _flyout;
    private readonly SoundFlyout _sound = new();
    private readonly CalendarFlyout _calendar = new();
    private StartMenu? _startMenu;
    private string _volumeGlyph = "\uE767";
    private readonly MenuPopup _menu = new();
    private readonly System.Windows.Forms.Timer _popupTimer = new() { Interval = 60 };
    private readonly uint _taskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated");
    private readonly string _glyphFamily;
    private readonly string _textFamily;

    private List<Group> _groups = new();
    private readonly List<string> _runOrder = new();
    private List<PinInfo> _pins = new();
    private DateTime _pinsLoaded = DateTime.MinValue;
    private readonly Dictionary<IntPtr, (string key, string? exe, string? aumid)> _winInfo = new();
    private readonly List<IntPtr> _recent = new();
    private readonly List<(MsNotifyIcon icon, Rectangle rect)> _inlineTray = new();

    private Rectangle _start, _chevron, _system, _clock, _desktop, _stats, _drivesBtn, _self, _battery;
    private Bitmap? _selfIcon;
    private readonly DrivesFlyout _drivesFly = new();
    private static int _driveCount = -1;
    private static DateTime _driveCheck;
    private string _statsText = "";
    private Hit _hover, _pressed;
    private IntPtr _lastForeground;
    private Bitmap? _buffer;
    private float _s = 1f;
    private bool _centered = true;
    private Color _accent = Color.FromArgb(76, 194, 255);
    private bool _wifi;
    private DateTime _netChecked = DateTime.MinValue;
    private string _clockText = "";
    private Font _clockFont = new("Segoe UI", 12f, GraphicsUnit.Pixel);
    private Font _glyphFont = new("Segoe MDL2 Assets", 16f, GraphicsUnit.Pixel);
    // Blinken (Programm will Aufmerksamkeit), Drag & Drop, Tooltip
    private readonly HashSet<IntPtr> _flashing = new();
    private uint _shellHookMsg;
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 120 };
    private readonly System.Windows.Forms.Timer _progressAnim = new() { Interval = 50 };
    private Group? _dragGroup;
    private Point _dragStart;
    private bool _dragging;
    private int _groupsX0, _stride;
    private readonly ToolTip _tip = new() { InitialDelay = 500, ShowAlways = true };
    private string? _tipText;
    private Group? _hoverCandidate;
    private DateTime _hoverSince;
    private DateTime? _leaveSince;

    public bool AllowClose { get; set; }

    public event Action<int>? HotkeyPressed;
    public event Action? TrayToggleRequested;
    public event Action? ExplorerRestarted;
    public event Action<IntPtr, bool>? DockRequested;
    /// <summary>Pins oder Reihenfolge geändert (speichern + andere Leiste aktualisieren).</summary>
    public event Action? PinsChanged;
    public event Action? SettingsRequested;
    /// <summary>Rechtsklick auf das SplitDesk-Symbol neben der Uhr (Bildschirmpunkt für das Menü).</summary>
    public event Action<Point>? SelfMenuRequested;
    public event Action? UseWindowsTaskbarRequested;

    public SplitTaskbar(Func<AppConfig> cfg, TrayHost tray)
    {
        _cfg = cfg;
        _tray = tray;
        _flyout = new TrayFlyout(tray);
        _glyphFamily = Fx.FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        _textFamily = "Segoe UI";

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        AutoScaleMode = AutoScaleMode.None;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque
                 | ControlStyles.ResizeRedraw, true);

        _popupTimer.Tick += (_, _) => OnPopupTimer();
        _refreshTimer.Tick += (_, _) => RefreshWindows(); // stoppt sich dort selbst
        _progressAnim.Tick += (_, _) => { if (Visible) Invalidate(); };
        Badges.Changed += () => { if (Visible) Invalidate(); };
        MouseBattery.Changed += ApplySettings;
        _tray.Changed += () =>
        {
            if (!Visible) return;
            Relayout();
            Invalidate();
            _flyout.RefreshIcons();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST); // nicht in Alt+Tab
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RegisterShellHookWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DeregisterShellHookWindow(IntPtr hwnd);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _shellHookMsg = Native.RegisterWindowMessage("SHELLHOOK");
        RegisterShellHookWindow(Handle);
        ApplyStyle();
    }

    private int R(float v) => (int)Math.Round(v * _s);

    // ---------------- Öffentliche Steuerung ----------------

    /// <summary>Transparenz/Unschärfe, Ausrichtung und Akzentfarbe aus Konfiguration und Windows übernehmen.</summary>
    public void ApplyStyle()
    {
        if (!IsHandleCreated) return;
        var cfg = _cfg();
        int alpha = (int)Math.Round(255 * (100 - Math.Clamp(cfg.TaskbarTransparency, 0, 100)) / 100.0);
        Fx.Acrylic(Handle, cfg.TaskbarBlur, Color.FromArgb(28, 28, 30), alpha);
        _centered = Fx.TaskbarCentered();
        _accent = Fx.AccentLight();
        Relayout();
        Invalidate();
    }

    public void ApplyBounds(Rectangle bounds)
    {
        Bounds = bounds;
        uint dpi = IsHandleCreated ? Native.GetDpiForWindow(Handle) : 96;
        float s = (dpi == 0 ? 96 : dpi) / 96f;
        if (Math.Abs(s - _s) > 0.01f)
        {
            _s = s;
            foreach (var g in _groups) { g.Icon = null; g.IconTried = false; }
        }
        _clockFont.Dispose();
        _glyphFont.Dispose();
        _clockFont = new Font(_textFamily, MathF.Round(12f * _s), GraphicsUnit.Pixel);
        _glyphFont = new Font(_glyphFamily, MathF.Round(16f * _s), GraphicsUnit.Pixel);
        Relayout();
        Invalidate();
    }

    private int _updatePercent = -1;

    /// <summary>Fortschritt eines Update-Downloads am SplitDesk-Symbol (-1 = keiner).</summary>
    public void SetUpdateProgress(int percent)
    {
        if (percent == _updatePercent) return;
        _updatePercent = percent;
        Invalidate(_self);
    }

    public void ReloadPinsNow()
    {
        ReloadPins();
        RefreshWindows();
    }

    /// <summary>Win+1 … Win+9: App an Position n wie ein Klick.</summary>
    public void ActivateIndex(int n)
    {
        if (n >= 0 && n < _groups.Count) ClickGroup(_groups[n]);
    }

    public void HidePopups()
    {
        _thumbs.HideNow();
        if (_flyout.Visible) _flyout.Hide();
        _popupTimer.Stop();
    }

    public void SetLastForeground(IntPtr h)
    {
        if (h == IntPtr.Zero || Win.IsOwnProcess(h)) return;
        h = Native.GetAncestor(h, Native.GA_ROOT);
        _lastForeground = h;
        _flashing.Remove(h);
        _recent.Remove(h);
        _recent.Insert(0, h);
        if (_recent.Count > 40) _recent.RemoveAt(_recent.Count - 1);
        Invalidate();
    }

    /// <summary>Im Spiel: hinter das Spiel legen. Sonst: immer im Vordergrund.</summary>
    public void SetGameMode(bool gameForeground, IntPtr game)
    {
        if (!IsHandleCreated) return;
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        if (gameForeground)
        {
            HidePopups();
            Native.SetWindowPos(Handle, Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            if (game != IntPtr.Zero) Native.SetWindowPos(Handle, game, 0, 0, 0, 0, flags);
        }
        else
        {
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        }
    }

    public void UpdateClock()
    {
        var now = DateTime.Now;
        var text = now.ToString("t") + "|" + now.ToString("d");
        if (text == _clockText) return;
        _clockText = text;
        Relayout();
        Invalidate();
    }

    // ---------------- Fenster & Pins einsammeln ----------------

    private (string key, string? exe, string? aumid) InfoFor(IntPtr h)
    {
        if (_winInfo.TryGetValue(h, out var info)) return info;
        var path = Win.ProcessPath(Win.Pid(h));
        bool frameHost = path != null && path.EndsWith("applicationframehost.exe", StringComparison.OrdinalIgnoreCase);
        if (path != null) path = Pins.MainExe(path); // Steam & Co.: Fenster gehört einem Hilfsprogramm
        string? aumid = path == null || frameHost ? WinShell.GetAumid(h) : null;
        // Store-/MSIX-Programme (z. B. Claude) liegen in einem Ordner mit Versionsnummer – nach der App-ID gruppieren,
        // sonst passt ein Pin nach dem nächsten App-Update nicht mehr.
        if (aumid == null && path != null && Pins.IsPackagedPath(path)) aumid = Win.ProcessAumid(Win.Pid(h));
        string key = aumid != null
            ? "aumid:" + aumid.ToLowerInvariant()
            : path != null && !frameHost ? path.ToLowerInvariant() : "hwnd:" + h.ToInt64();
        info = (key, frameHost ? null : path, aumid);
        if (aumid != null || !frameHost) _winInfo[h] = info; // Store-App ohne ID: später nochmal versuchen
        return info;
    }

    private string _pinsSignature = "";

    // App-ID, die ein Fenster selbst angibt (für die Zuordnung zu Pins); "" = keine
    private readonly Dictionary<IntPtr, string> _winAumid = new();

    /// <summary>Passenden Pin für ein laufendes Programm suchen (App-ID, Exe im Pin-Ordner, Explorer).</summary>
    private PinInfo? MatchPin(string? exePath, string? aumid, List<IntPtr> windows)
    {
        string? exeName = null, exeLower = null;
        if (exePath != null)
        {
            exeLower = exePath.ToLowerInvariant();
            exeName = Path.GetFileName(exeLower);
        }

        string? winAumid = aumid?.ToLowerInvariant();
        if (winAumid == null && windows.Count > 0)
        {
            var h = windows[0];
            if (!_winAumid.TryGetValue(h, out var a)) _winAumid[h] = a = WinShell.GetAumid(h)?.ToLowerInvariant() ?? "";
            if (a.Length > 0) winAumid = a;
        }

        foreach (var p in _pins)
            if (p.MatchAumid != null && winAumid != null && p.MatchAumid == winAumid) return p;

        if (exeName != null)
        {
            foreach (var p in _pins)
                if (p.MatchExe == exeName && (p.MatchDir == null || exeLower!.StartsWith(p.MatchDir, StringComparison.Ordinal)))
                    return p;

            // Explorer-Pin von Windows 11 ist keine Exe-Verknüpfung, sondern nur eine App-ID
            if (exeName == "explorer.exe")
                foreach (var p in _pins)
                    if (p.MatchAumid == "microsoft.windows.explorer") return p;
        }
        return null;
    }

    private void ReloadPins()
    {
        _pinsSignature = Pins.Signature(_cfg());
        _pins = Pins.Load(_cfg());
        _pinsLoaded = DateTime.UtcNow;
    }

    /// <summary>Pins nur neu laden, wenn sich an Dateien, Reihenfolge oder eigenen Pins etwas geändert hat.</summary>
    private void ReloadPinsIfChanged()
    {
        _pinsLoaded = DateTime.UtcNow;
        if (Pins.Signature(_cfg()) != _pinsSignature) ReloadPins();
    }

    public void RefreshWindows()
    {
        if (_dragging) return;
        _refreshTimer.Stop();
        if (IsDisposed || Disposing) return; // beim Beenden kann der Timer noch einmal nachlaufen
        try { Perf.Run("Taskleiste aktualisieren", RefreshWindowsCore); }
        catch (Exception ex) { Log.WriteLimited("refresh", "RefreshWindows: " + ex); }
    }

    /// <summary>Fingerabdruck dessen, was die Leiste zeigt – unverändert → nicht neu zeichnen.</summary>
    private string _shownSignature = "";

    private string ShownSignature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var g in _groups)
        {
            sb.Append(g.Key).Append(g.Pin != null ? "+p" : "")
              .Append("+i").Append(g.Icon == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(g.Icon)).Append(':');
            foreach (var h in g.Windows) sb.Append(h.ToInt64()).Append(',');
            sb.Append(';');
        }
        sb.Append(_wifi);
        return sb.ToString();
    }

    private void RefreshWindowsCore()
    {
        if ((DateTime.UtcNow - _pinsLoaded).TotalSeconds > 20) ReloadPinsIfChanged();

        var wins = Win.AppWindows(); // gemeinsam mit der anderen Leiste, kurz zwischengespeichert

        var running = new Dictionary<string, List<IntPtr>>();
        var infos = new Dictionary<string, (string? exe, string? aumid)>();
        foreach (var h in Enumerable.Reverse(wins)) // älteste zuerst
        {
            var info = InfoFor(h);
            if (!running.TryGetValue(info.key, out var list)) running[info.key] = list = new List<IntPtr>();
            list.Add(h);
            infos.TryAdd(info.key, (info.exe, info.aumid));
        }

        // Laufende Programme zum passenden Pin legen, auch wenn der Pfad nicht exakt passt –
        // sonst steht z. B. Discord oder der Explorer zweimal in der Leiste (Pin + offenes Fenster)
        var pinKeys = new HashSet<string>(_pins.Select(p => p.Key));
        foreach (var key in running.Keys.ToList())
        {
            if (pinKeys.Contains(key)) continue;
            var (exe, aumid) = infos[key];
            var pin = MatchPin(exe, aumid, running[key]);
            if (pin == null) continue;
            if (!running.TryGetValue(pin.Key, out var into)) running[pin.Key] = into = new List<IntPtr>();
            into.AddRange(running[key]);
            running.Remove(key);
            infos.TryAdd(pin.Key, infos[key]);
        }

        var old = new Dictionary<string, Group>();
        foreach (var g in _groups) old.TryAdd(g.Key, g);
        Group Take(string key)
        {
            if (!old.TryGetValue(key, out var g)) old[key] = g = new Group { Key = key };
            return g;
        }

        var result = new List<Group>();
        var used = new HashSet<string>();
        foreach (var pin in _pins)
        {
            if (!used.Add(pin.Key)) continue;
            var g = Take(pin.Key);
            if (g.Pin?.IconSource != pin.IconSource) { g.Icon = null; g.IconTried = false; }
            g.Pin = pin;
            g.Name = pin.Name;
            result.Add(g);
        }

        _runOrder.RemoveAll(k => !running.ContainsKey(k) || used.Contains(k));
        foreach (var key in running.Keys)
            if (!used.Contains(key) && !_runOrder.Contains(key)) _runOrder.Add(key);
        foreach (var key in _runOrder)
        {
            var g = Take(key);
            if (g.Pin != null) { g.Pin = null; g.Name = ""; g.Icon = null; g.IconTried = false; }
            result.Add(g);
        }

        // Eigene Reihenfolge (Drag & Drop); Neues kommt hinten dran
        var order = _cfg().TaskbarOrder;
        if (order.Count > 0)
        {
            var idx = new Dictionary<string, int>();
            for (int i = 0; i < order.Count; i++) idx.TryAdd(order[i], i);
            result = result.Select((g, i) => (g, i))
                .OrderBy(t => idx.TryGetValue(t.g.Key, out var o) ? o : int.MaxValue)
                .ThenBy(t => t.i)
                .Select(t => t.g)
                .ToList();
        }

        foreach (var g in result)
        {
            var now = running.TryGetValue(g.Key, out var l) ? l : new List<IntPtr>();
            g.Windows.RemoveAll(h => !now.Contains(h));
            foreach (var h in now)
                if (!g.Windows.Contains(h))
                {
                    g.Windows.Add(h);
                    if (g.IconFallback) g.IconTried = false; // neues Fenster: vielleicht liefert es ein Icon
                }

            if (infos.TryGetValue(g.Key, out var inf))
            {
                g.ExePath ??= inf.exe;
                if (g.Aumid == null && inf.aumid != null)
                {
                    g.Aumid = inf.aumid;
                    g.IconTried = false;
                }
            }
            if (g.Name.Length == 0) g.Name = AppName(g);
            if ((g.Icon == null || g.IconFallback) && (!g.IconTried || DateTime.UtcNow >= g.IconRetryAt)) LoadIcon(g);
        }

        // Symbole hier bewusst nicht freigeben: ein offenes Kontextmenü oder Vorschaubild kann sie noch
        // zeichnen (führte sonst zum Absturz). Den Speicher räumt .NET selbst auf.
        _groups = result;

        foreach (var h in _winInfo.Keys.Where(k => !Native.IsWindow(k)).ToList()) _winInfo.Remove(h);
        foreach (var h in _winAumid.Keys.Where(k => !Native.IsWindow(k)).ToList()) _winAumid.Remove(h);
        _flashing.RemoveWhere(h => !Native.IsWindow(h));
        _recent.RemoveAll(h => !Native.IsWindow(h));

        // WLAN oder Kabel? Die Abfrage kann dauern – im Hintergrund, Ergebnis kommt beim nächsten Mal an
        if ((DateTime.UtcNow - _netChecked).TotalSeconds > 10)
        {
            _netChecked = DateTime.UtcNow;
            _ = Task.Run(() =>
            {
                bool wifi;
                try
                {
                    wifi = NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                        n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
                }
                catch { wifi = false; }
                if (wifi == _wifi) return;
                try { BeginInvoke(new Action(() => { _wifi = wifi; Invalidate(); })); } catch { }
            });
        }

        // Nur neu anordnen und zeichnen, wenn sich etwas Sichtbares geändert hat
        var sig = ShownSignature();
        if (sig != _shownSignature)
        {
            _shownSignature = sig;
            Relayout();
            Invalidate();
        }

        if (_thumbs.Visible && _thumbs.Group is Group tg)
        {
            if (!_groups.Contains(tg) || tg.Windows.Count == 0) _thumbs.HideNow();
            else _thumbs.UpdateWindows(tg.Windows);
        }
    }

    private static string AppName(Group g)
    {
        try
        {
            if (g.ExePath != null)
            {
                var vi = FileVersionInfo.GetVersionInfo(g.ExePath);
                if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription!.Trim();
                return Path.GetFileNameWithoutExtension(g.ExePath);
            }
        }
        catch { }
        return g.Windows.Count > 0 ? Win.Title(g.Windows[0]) : "";
    }

    private void LoadIcon(Group g)
    {
        g.IconTried = true;
        int size = _s >= 1.5f ? 48 : 32;

        // Mehrere Wege probieren – nicht jede Verknüpfung liefert über jeden Weg ein Icon
        var sources = new List<string>();
        if (g.Pin != null) sources.Add(g.Pin.IconSource);
        if (g.Aumid != null) sources.Add(Pins.AppsFolderPrefix + g.Aumid);
        if (g.Pin?.Target is { Length: > 0 } t) sources.Add(t);
        if (g.ExePath != null) sources.Add(g.ExePath);

        sources = sources.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Programme ohne eigenes Icon (z. B. Minecraft Launcher): Windows liefert dafür nur das leere
        // Standard-Symbol. Diese Quellen erst ganz zum Schluss nehmen.
        var plain = sources.Where(WinShell.HasNoOwnIcon).ToList();
        var good = sources.Except(plain).ToList();

        // Xbox-Programme: Icon über die App-ID aus der appxmanifest.xml neben der Exe (wie Windows)
        foreach (var exe in new[] { g.Pin?.Target, g.Pin?.IconSource, g.ExePath })
            if (exe != null && plain.Count > 0 && Pins.ManifestApp(exe) is { } app) { good.Add(app); break; }

        g.IconFallback = false;
        if (IconFrom(good, size) is { } icon) { g.Icon = icon; return; }
        if (g.Windows.Count > 0)
        {
            // App-ID des Prozesses (Store- und Xbox-Programme), sonst das Icon des Fensters
            if (plain.Count > 0 && Win.ProcessAumid(Win.Pid(g.Windows[0])) is { } id
                && WinShell.ShellIcon(Pins.AppsFolderPrefix + id, size) is { } appIcon) { g.Icon = appIcon; return; }
            if (WinShell.WindowIcon(g.Windows[0], size) is { } winIcon) { g.Icon = winIcon; return; }
        }
        g.Icon = IconFrom(plain, size);
        g.IconFallback = g.Icon != null;
        g.IconRetryAt = DateTime.UtcNow.AddSeconds(15);
        if (g.Icon == null) Log.Write($"Kein Icon für {g.Name} ({string.Join(" | ", sources)})");
    }

    private static Bitmap? IconFrom(List<string> sources, int size)
    {
        foreach (var src in sources)
            if (WinShell.ShellIcon(src, size) is { } icon) return icon;
        foreach (var src in sources)
            if (!src.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                && WinShell.FileIcon(src, size) is { } icon) return icon;
        return null;
    }

    // ---------------- Layout ----------------

    private void Relayout()
    {
        int w = ClientSize.Width, h = ClientSize.Height;
        if (w <= 0 || h <= 0) return;
        // Maße wie Windows 11 bei 100 %: Knöpfe 40×40, Abstand 44 px
        int bw = R(40), bh = R(40), top = (h - bh) / 2;

        int x = w;
        // Kein „Desktop anzeigen“-Knopf mehr (auf Wunsch entfernt) – nur etwas Rand
        _desktop = Rectangle.Empty;
        x -= R(4);

        var parts = (_clockText.Length > 0 ? _clockText : DateTime.Now.ToString("t") + "|" + DateTime.Now.ToString("d")).Split('|');
        int textW;
        using (var g = CreateGraphics())
        {
            // genau messen (ohne die Zusatzränder von GDI+), sonst entsteht links neben der Uhr eine Lücke
            textW = (int)Math.Ceiling(parts.Max(p => g.MeasureString(p, _clockFont, int.MaxValue, StringFormat.GenericTypographic).Width));
        }
        int cw = textW + R(14) + BadgeWidth();
        _clock = new Rectangle(x - cw, top, cw, bh);
        x = _clock.Left;

        // SplitDesk selbst – fester Platz zwischen Lautstärke und Uhr
        _self = new Rectangle(x - R(28), top, R(28), bh);
        x = _self.Left;

        // Netzwerk + Lautstärke als gemeinsame Fläche (wie Windows 11)
        int sysW = Brightness.Supported == true ? R(76) : R(54);
        _system = new Rectangle(x - sysW, top, sysW, bh);
        x = _system.Left;

        // Netzlaufwerke (nur wenn welche verbunden sind)
        if (DriveCount() > 0)
        {
            _drivesBtn = new Rectangle(x - R(34), top, R(34), bh);
            x = _drivesBtn.Left - R(2);
        }
        else _drivesBtn = Rectangle.Empty;

        // Maus-Akku: breiter als die Tray-Symbole, Ziffern etwa so groß wie bei der Uhr
        if (MouseBattery.Shown is { } mouse)
        {
            int mw = BatterySize(mouse).Width + R(8);
            _battery = new Rectangle(x - mw, top, mw, bh);
            x = _battery.Left;
        }
        else _battery = Rectangle.Empty;

        // CPU/GPU: Auslastung und Temperatur – ganz links in der Leiste (wie die Widgets bei Windows 11)
        if (_cfg().ShowSysStats && StatRows().Count > 0)
        {
            int sw = _statsWidth = NeededStatsWidth();
            _stats = new Rectangle(R(6), top, sw, bh);
        }
        else _stats = Rectangle.Empty;
        int leftLimit = _stats.IsEmpty ? R(8) : _stats.Right + R(10);

        _inlineTray.Clear();
        var pinned = _tray.Running ? _tray.Pinned : Array.Empty<MsNotifyIcon>();
        for (int i = pinned.Count - 1; i >= 0; i--)
        {
            var r = new Rectangle(x - R(30), top, R(30), bh);
            _inlineTray.Insert(0, (pinned[i], r));
            x = r.Left;
        }

        _chevron = new Rectangle(x - R(28), top, R(28), bh);
        int rightLimit = _chevron.Left - R(12);

        int n = 1 + _groups.Count;
        int stride = R(44);
        int total = stride * (n - 1) + bw;
        int avail = rightLimit - leftLimit;
        if (total > avail && n > 1)
        {
            stride = Math.Max(R(28), (avail - bw) / (n - 1));
            total = stride * (n - 1) + bw;
        }
        int x0 = _centered ? Math.Max(leftLimit, (w - total) / 2) : leftLimit + R(4);
        x0 = Math.Max(R(4), Math.Min(x0, rightLimit - total));

        _start = new Rectangle(x0, top, bw, bh);
        _groupsX0 = x0 + stride;
        _stride = stride;
        for (int i = 0; i < _groups.Count; i++)
            _groups[i].Bounds = new Rectangle(x0 + (i + 1) * stride, top, Math.Min(bw, stride - R(2)), bh);

        if (Program.TestMode && Visible)
        {
            string Pos(Rectangle r) => $"{Left + r.X + r.Width / 2},{Top + r.Y + r.Height / 2}";
            Log.Write($"TEST bar={Left} start={Pos(_start)} system={Pos(_system)} clock={Pos(_clock)} self={Pos(_self)} " + (_battery.IsEmpty ? "" : $"akku={Pos(_battery)} ") +
                      string.Join(' ', _groups.Select(g => $"g:{Path.GetFileName(g.ExePath ?? g.Key).Replace(' ', '_').ToLowerInvariant()}={Pos(g.Bounds)}")));
        }
    }

    /// <summary>Größe des Akkus in der Leiste – mit Zahl richtet sie sich nach der gewählten Schriftgröße.</summary>
    private Size BatterySize(MouseBattery.Display battery)
    {
        if (!battery.Number) return new Size(R(30), R(15));
        var text = _cfg().MouseBatteryPercent ? battery.Level + "%" : battery.Level.ToString();
        var size = BatteryArt.SizeFor(Math.Clamp(_cfg().MouseBatteryFontSize, 8, 16) * _s, text);
        return new Size((int)Math.Ceiling(size.Width), (int)Math.Round(size.Height));
    }

    // ---------------- Zeichnen ----------------

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e) => Perf.Run("Taskleiste zeichnen", () => PaintCore(e));

    private void PaintCore(PaintEventArgs e)
    {
        var size = ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        if (_buffer == null || _buffer.Size != size)
        {
            _buffer?.Dispose();
            _buffer = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        }
        object? pending;
        using (var g = Graphics.FromImage(_buffer))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.None; // ganze Pixel – Symbole bleiben scharf
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.TextContrast = 2; // kräftigere, schärfere Kanten (Standard 4)
            Txt.Begin(g);
            // Ein Zeichenfehler darf nicht das ganze Programm beenden
            try { Draw(g); }
            catch (Exception ex) { Log.WriteLimited("paint-bar", "Taskleiste zeichnen: " + ex); }
            pending = Txt.Take(g);
        }
        Txt.Flush(_buffer, pending);
        e.Graphics.CompositingMode = CompositingMode.SourceCopy;
        e.Graphics.DrawImageUnscaled(_buffer, 0, 0);
    }

    private bool IsActive(Group g) =>
        _lastForeground != IntPtr.Zero && g.Windows.Contains(_lastForeground) && !Native.IsIconic(_lastForeground);

    private void DrawButton(Graphics g, Rectangle r, Hit me, bool active)
    {
        bool hover = _hover == me, pressed = _pressed == me && hover;
        int a = pressed ? 12 : hover && active ? 30 : hover ? 22 : active ? 16 : 0;
        Fx.FillRound(g, Color.FromArgb(a, 255, 255, 255), r, R(4));
    }

    private void Draw(Graphics g)
    {
        using var white = new SolidBrush(Color.White);

        // Start
        var startHit = new Hit(Part.Start);
        DrawButton(g, _start, startHit, false);
        DrawStartIcon(g, _start, _pressed == startHit && _hover == startHit);

        // Apps
        bool anyIndeterminate = false;
        foreach (var grp in _groups)
        {
            var hit = new Hit(Part.Group, grp);
            bool active = IsActive(grp);
            bool flash = !active && grp.Windows.Any(_flashing.Contains);
            if (flash) Fx.FillRound(g, Color.FromArgb(95, 255, 140, 40), grp.Bounds, R(4));
            DrawButton(g, grp.Bounds, hit, active);
            int sz = _pressed == hit && _hover == hit ? R(20) : R(24);
            var ir = new Rectangle(grp.Bounds.X + (grp.Bounds.Width - sz) / 2,
                grp.Bounds.Y + (grp.Bounds.Height - sz) / 2 - R(1), sz, sz);
            if (grp.Icon != null) g.DrawImage(grp.Icon, ir);
            else Txt.Draw(g, "", _glyphFont, white, ir, Fx.Center);

            // Abzeichen (z. B. ungelesene Discord-Nachrichten) und Fortschritt, wie Programme sie Windows melden
            bool badge = false;
            var pst = Badges.ProgressState.None;
            int pval = 0;
            foreach (var w in grp.Windows)
            {
                if (Badges.HasOverlay(w)) badge = true;
                var p = Badges.GetProgress(w);
                if (pst == Badges.ProgressState.None && p.state != Badges.ProgressState.None) (pst, pval) = p;
            }
            // Abzeichen an einem versteckten Fenster (Programm läuft nur im Tray, z. B. Discord) → beim Pin zeigen
            if (!badge && grp.Pin != null)
                foreach (var w in Badges.OverlayWindows)
                {
                    if (grp.Windows.Contains(w) || !Native.IsWindow(w)) continue;
                    var info = InfoFor(w);
                    if (info.key == grp.Key || MatchPin(info.exe, info.aumid, new List<IntPtr> { w }) == grp.Pin) { badge = true; break; }
                }

            if (pst != Badges.ProgressState.None)
            {
                // Fortschrittsbalken ersetzt den Strich unter dem Symbol
                int ih = Math.Max(2, R(3));
                var track = new RectangleF(grp.Bounds.X + R(6), grp.Bounds.Bottom - ih - R(1), grp.Bounds.Width - R(12), ih);
                Fx.FillRound(g, Color.FromArgb(70, 255, 255, 255), track, ih / 2f);
                var col = pst.HasFlag(Badges.ProgressState.Error) ? Color.FromArgb(232, 17, 35)
                        : pst.HasFlag(Badges.ProgressState.Paused) ? Color.FromArgb(252, 200, 0)
                        : Color.FromArgb(6, 176, 37);
                if (pst.HasFlag(Badges.ProgressState.Indeterminate))
                {
                    anyIndeterminate = true;
                    float seg = track.Width * 0.35f;
                    float pos = (Environment.TickCount64 % 1200) / 1200f * (track.Width + seg) - seg;
                    float x0 = Math.Max(track.X, track.X + pos), x1 = Math.Min(track.Right, track.X + pos + seg);
                    if (x1 > x0) Fx.FillRound(g, col, new RectangleF(x0, track.Y, x1 - x0, ih), ih / 2f);
                }
                else
                {
                    float fw = Math.Max(ih, track.Width * pval / Badges.ProgressMax);
                    Fx.FillRound(g, col, new RectangleF(track.X, track.Y, fw, ih), ih / 2f);
                }
            }
            else if (grp.Windows.Count > 0)
            {
                int iw = active || flash ? R(16) : R(6), ih = Math.Max(2, R(3));
                var col = flash ? Color.FromArgb(255, 160, 60) : active ? _accent : Color.FromArgb(157, 157, 160);
                Fx.FillRound(g, col, new RectangleF(grp.Bounds.X + (grp.Bounds.Width - iw) / 2f,
                    grp.Bounds.Bottom - ih - R(1), iw, ih), ih / 2f);
            }

            if (badge)
            {
                // kleiner roter Punkt oben rechts am Symbol, mit dunklem Rand zum Abheben
                float rd = R(4), ring = R(2);
                float cx = ir.Right - rd / 2f, cy = ir.Top + rd / 2f;
                var oldMode = g.SmoothingMode;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(Color.FromArgb(28, 28, 28)))
                    g.FillEllipse(b, cx - rd - ring, cy - rd - ring, (rd + ring) * 2, (rd + ring) * 2);
                using (var b = new SolidBrush(Color.FromArgb(232, 17, 35)))
                    g.FillEllipse(b, cx - rd, cy - rd, rd * 2, rd * 2);
                g.SmoothingMode = oldMode;
            }
        }

        // Unbestimmter Fortschritt läuft als Animation – Timer nur, solange es einen gibt
        if (anyIndeterminate != _progressAnim.Enabled)
        {
            if (anyIndeterminate) _progressAnim.Start(); else _progressAnim.Stop();
        }

        // Pfeil
        var chevHit = new Hit(Part.Chevron);
        DrawButton(g, _chevron, chevHit, _flyout.Visible);
        using (var small = new Font(_glyphFamily, MathF.Round(12f * _s), GraphicsUnit.Pixel))
            Txt.Draw(g, _flyout.Visible ? "" : "", small, white, _chevron, Fx.Center);

        // Tray direkt in der Leiste
        foreach (var (icon, r) in _inlineTray)
        {
            DrawButton(g, r, new Hit(Part.Tray, null, icon), false);
            var img = _tray.Image(icon);
            int sz = R(16);
            if (img != null) g.DrawImage(img, new Rectangle(r.X + (r.Width - sz) / 2, r.Y + (r.Height - sz) / 2, sz, sz));
        }

        // Maus-Akku
        if (!_battery.IsEmpty && MouseBattery.Shown is { } battery)
        {
            DrawButton(g, _battery, new Hit(Part.Battery), false);
            var size = BatterySize(battery);
            BatteryArt.Draw(g, new Rectangle(_battery.X + R(3), _battery.Y + (_battery.Height - size.Height) / 2, size.Width, size.Height),
                battery.Level, battery.Charging, battery.Number, _cfg().MouseBatteryPercent);
        }

        // Netzwerk + Lautstärke
        if (!_system.IsEmpty)
        {
            DrawButton(g, _system, new Hit(Part.System), false);
            // Netzwerk | (Helligkeit) | Lautstärke – je 26 px Abstand, mittig
            bool bright = Brightness.Supported == true;
            int c = _system.X + _system.Width / 2, step = R(24);
            var left = new Rectangle(c - (bright ? step : step / 2) - R(12), _system.Y, R(24), _system.Height);
            var right = new Rectangle(c + (bright ? step : step / 2) - R(12), _system.Y, R(24), _system.Height);
            if (bright)
                Txt.Draw(g, "\uE706", _glyphFont, white, new Rectangle(c - R(12), _system.Y, R(24), _system.Height), Fx.Center);
            Txt.Draw(g, _wifi ? "" : "", _glyphFont, white, left, Fx.Center);
            Txt.Draw(g, _volumeGlyph, _glyphFont, white, right, Fx.Center);
        }

        // Uhr
        DrawButton(g, _clock, new Hit(Part.Clock), false);
        var parts = _clockText.Split('|');
        if (parts.Length == 2)
        {
            // rechtsbündig wie bei Windows 11
            int lh = R(16), pad = R(6) + BadgeWidth();
            var r1 = new Rectangle(_clock.X, _clock.Y + _clock.Height / 2 - lh, _clock.Width - pad, lh);
            var r2 = new Rectangle(_clock.X, _clock.Y + _clock.Height / 2, _clock.Width - pad, lh);
            if (Notes.Count > 0)
            {
                // Zahl der Mitteilungen rechts neben der Uhr (wie Windows 11)
                int d = R(18);
                var c = new Rectangle(_clock.Right - R(8) - d, _clock.Y + (_clock.Height - d) / 2, d, d);
                using var b = new SolidBrush(Color.FromArgb(70, 255, 255, 255));
                g.FillEllipse(b, c);
                using var f = new Font(_clockFont.FontFamily, MathF.Round(10f * _s), FontStyle.Bold, GraphicsUnit.Pixel);
                Txt.Draw(g, Notes.Count > 9 ? "9+" : Notes.Count.ToString(), f, white, c, Fx.Center);
            }
            Txt.Draw(g, parts[0], _clockFont, white, r1, RightAligned);
            Txt.Draw(g, parts[1], _clockFont, white, r2, RightAligned);
        }

        if (!_stats.IsEmpty) DrawStats(g);
        if (!_self.IsEmpty)
        {
            DrawButton(g, _self, new Hit(Part.Self), false);
            int isz = R(16);
            _selfIcon ??= AppIcon.AsBitmap(isz >= 24 ? 32 : 16);
            g.DrawImage(_selfIcon, new Rectangle(_self.X + (_self.Width - isz) / 2, _self.Y + (_self.Height - isz) / 2, isz, isz));
            if (_updatePercent >= 0)
            {
                // Update wird geladen: kleiner Balken unter dem Symbol
                int ih = Math.Max(2, R(3));
                var track = new RectangleF(_self.X + R(4), _self.Bottom - ih - R(1), _self.Width - R(8), ih);
                Fx.FillRound(g, Color.FromArgb(70, 255, 255, 255), track, ih / 2f);
                Fx.FillRound(g, _accent, track with { Width = Math.Max(ih, track.Width * _updatePercent / 100f) }, ih / 2f);
            }
        }
        if (!_drivesBtn.IsEmpty)
        {
            DrawButton(g, _drivesBtn, new Hit(Part.Drives), _drivesFly.Visible);
            Txt.Draw(g, "\uE8CE", _glyphFont, white, _drivesBtn, Fx.Center);
        }

    }

    private static readonly StringFormat RightAligned = new()
    {
        Alignment = StringAlignment.Far,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap,
    };

    /// <summary>Eigenes Startsymbol: zwei Hälften (links Akzentfarbe).</summary>
    private void DrawStartIcon(Graphics g, Rectangle r, bool pressed)
    {
        var cfg = _cfg();
        float sz = pressed ? R(19) : R(22);
        StartIcon.Draw(g, r, sz, cfg.StartIconShape, StartIcon.ColorFor(cfg.StartIconColor, _accent));
    }

    // ---------------- Maus ----------------

    private Hit HitTest(Point p)
    {
        if (_start.Contains(p)) return new Hit(Part.Start);
        foreach (var g in _groups)
            if (g.Bounds.Contains(p)) return new Hit(Part.Group, g);
        if (_chevron.Contains(p)) return new Hit(Part.Chevron);
        foreach (var (icon, r) in _inlineTray)
            if (r.Contains(p)) return new Hit(Part.Tray, null, icon);
        if (_system.Contains(p)) return new Hit(Part.System);
        if (_self.Contains(p)) return new Hit(Part.Self);
        if (_battery.Contains(p)) return new Hit(Part.Battery);
        if (_stats.Contains(p)) return new Hit(Part.Stats);
        if (_drivesBtn.Contains(p)) return new Hit(Part.Drives);
        if (_clock.Contains(p)) return new Hit(Part.Clock);
        if (_desktop.Contains(p)) return new Hit(Part.Desktop);
        return default;
    }

    private Rectangle TrayRect(MsNotifyIcon icon)
    {
        foreach (var (i, r) in _inlineTray)
            if (ReferenceEquals(i, icon)) return RectangleToScreen(r);
        return Rectangle.Empty;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_dragGroup != null && e.Button == MouseButtons.Left)
        {
            if (!_dragging && Math.Abs(e.X - _dragStart.X) > R(6))
            {
                _dragging = true;
                _thumbs.HideNow();
                _tip.SetToolTip(this, null);
            }
            if (_dragging)
            {
                int target = Math.Clamp((int)Math.Round((e.X - _groupsX0 - R(20)) / (double)Math.Max(1, _stride)), 0, _groups.Count - 1);
                int cur = _groups.IndexOf(_dragGroup);
                if (cur >= 0 && target != cur)
                {
                    _groups.RemoveAt(cur);
                    _groups.Insert(target, _dragGroup);
                    Relayout();
                }
                Invalidate();
                return;
            }
        }

        var hit = HitTest(e.Location);
        if (hit != _hover)
        {
            if (_hover.Tray != null) _tray.MouseLeave(_hover.Tray);
            if (hit.Tray != null) _tray.MouseEnter(hit.Tray, TrayRect(hit.Tray));
            _hover = hit;
            UpdateTooltip(hit);
            Invalidate();
        }
        else if (hit.Tray != null)
        {
            _tray.MouseMove(hit.Tray);
        }
        if (hit.Group is { Windows.Count: > 0 } || _thumbs.Visible) _popupTimer.Start();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover.Tray != null) _tray.MouseLeave(_hover.Tray);
        _hover = default;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var hit = HitTest(e.Location);
        _pressed = hit;
        _thumbs.HideNow();
        _tip.SetToolTip(this, null);
        _tipText = null;
        if (e.Button == MouseButtons.Left && hit.Group != null)
        {
            _dragGroup = hit.Group;
            _dragStart = e.Location;
            _dragging = false;
        }
        if (hit.Tray != null) _tray.MouseDown(hit.Tray, e.Button, TrayRect(hit.Tray));
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging)
        {
            // neue Reihenfolge merken (gilt für beide Leisten)
            _cfg().TaskbarOrder = _groups.Select(g => g.Key).ToList();
            _dragging = false;
            _dragGroup = null;
            _pressed = default;
            PinsChanged?.Invoke();
            Invalidate();
            return;
        }
        _dragGroup = null;
        var hit = HitTest(e.Location);
        if (hit.Tray != null) _tray.MouseUp(hit.Tray, e.Button, TrayRect(hit.Tray));
        else if (hit == _pressed && hit.Part == Part.Self && e.Button == MouseButtons.Right)
            SelfMenuRequested?.Invoke(PointToScreen(new Point(_self.Right, _self.Top)));
        else if (hit == _pressed && e.Button == MouseButtons.Right
                 && hit.Part is Part.None or Part.Clock or Part.System or Part.Chevron or Part.Desktop or Part.Battery)
            ShowBarMenu();
        else if (hit == _pressed && hit.Part != Part.None) OnClick(hit, e.Button);
        _pressed = default;
        Invalidate();
    }

    /// <summary>Kurzer Name beim Drüberfahren (nur wenn keine Vorschaubilder kommen).</summary>
    private void UpdateTooltip(Hit hit)
    {
        string? text = hit.Part switch
        {
            Part.Start => "Start",
            Part.Group when hit.Group is { Windows.Count: 0 } g => g.Name,
            Part.Tray => hit.Tray?.Title,
            Part.Clock => DateTime.Now.ToString("D"),
            Part.Desktop => L.T("Desktop anzeigen", "Show desktop"),
            Part.Stats => StatsTooltip(),
            Part.Self => L.T("SplitDesk – Klick: Einstellungen, Rechtsklick: Menü", "SplitDesk – click: settings, right-click: menu"),
            Part.Drives => L.T("Netzlaufwerke", "Network drives"),
            Part.Battery => MouseBattery.Shown?.Text,
            _ => null,
        };
        if (text == _tipText) return;
        _tipText = text;
        _tip.SetToolTip(this, string.IsNullOrWhiteSpace(text) ? null : text);
    }

    private void OnClick(Hit hit, MouseButtons button)
    {
        switch (hit.Part)
        {
            case Part.Start:
                if (button == MouseButtons.Right) Win.Tap(Native.VK_LWIN, (byte)'X');
                else if (_cfg().OwnStartMenu) ToggleStart();
                else OpenWindowsStart();
                break;
            case Part.Group:
                var g = hit.Group!;
                if (button == MouseButtons.Left && (ModifierKeys & Keys.Control) != 0) Launch(g, admin: true);
                else if (button == MouseButtons.Left && (ModifierKeys & Keys.Shift) != 0) Launch(g);
                else if (button == MouseButtons.Left) ClickGroup(g);
                else if (button == MouseButtons.Middle) CloseGroupWindow(g);
                else if (button == MouseButtons.Right) ShowGroupMenu(g);
                break;
            case Part.Chevron:
                ToggleFlyout();
                break;
            case Part.System:
                if (button == MouseButtons.Left) ToggleSound();
                else Win.Tap(Native.VK_LWIN, (byte)'A');
                break;
            case Part.Clock:
                if (button == MouseButtons.Left) ToggleCalendar();
                else Win.Tap(Native.VK_LWIN, Native.VK_N);
                break;
            case Part.Desktop:
                Win.Tap(Native.VK_LWIN, (byte)'D');
                break;
            case Part.Stats:
                Win.Open("taskmgr.exe");
                break;
            case Part.Self:
            case Part.Battery:
                if (button == MouseButtons.Left) SettingsRequested?.Invoke();
                break;
            case Part.Drives:
                if (_drivesFly.Visible || _drivesFly.JustClosed) { _drivesFly.CloseFlyout(); break; }
                HidePopups();
                _drivesFly.ShowAt(RectangleToScreen(_drivesBtn), Top, PopupClamp(), _s);
                break;
        }
    }

    /// <summary>
    /// Startmenü von Open-Shell / Classic Shell direkt über den eigenen Startknopf schieben.
    /// (Das Windows-11-Startmenü lässt sich nicht verschieben.)
    /// </summary>
    private void MoveStartMenuSoon()
    {
        var anchor = RectangleToScreen(_start);
        var clamp = Bounds;
        int barTop = Top, ticks = 0;
        bool seen = false, logged = false;
        var before = new HashSet<IntPtr>();
        Native.EnumWindows((h, _) => { if (Native.IsWindowVisible(h)) before.Add(h); return true; }, IntPtr.Zero);

        var timer = new System.Windows.Forms.Timer { Interval = 15 };
        timer.Tick += (_, _) =>
        {
            ticks++;
            IntPtr main = IntPtr.Zero;
            var fresh = new List<IntPtr>();
            var companions = new List<IntPtr>();
            Native.EnumWindows((h, _) =>
            {
                if (!Native.IsWindowVisible(h)) return true;
                if (!before.Contains(h) && !Win.IsOwnProcess(h)) fresh.Add(h);
                var cls = Win.ClassName(h);
                // Windows-7-Startmenü (Start11 "Windows 7"-Stil u. a.): DV2ControlHost + Benutzerbild
                if (cls == "DV2ControlHost")
                {
                    if (main == IntPtr.Zero) main = h;
                    return true;
                }
                if (cls == "Desktop User Picture" || cls == "#32770" && Win.ExeName(h).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                {
                    companions.Add(h);
                    return true;
                }
                bool isMenu = cls.Contains("MenuContainer", StringComparison.OrdinalIgnoreCase)
                              || cls.Contains("StartMenu", StringComparison.OrdinalIgnoreCase)
                              && !cls.Contains("Experience", StringComparison.OrdinalIgnoreCase);
                // Hauptmenü = kein Besitzer (Untermenüs gehören zum Hauptmenü)
                if (isMenu && main == IntPtr.Zero && Native.GetWindow(h, Native.GW_OWNER) == IntPtr.Zero) main = h;
                return true;
            }, IntPtr.Zero);

            if (!logged && ticks == 40)
            {
                logged = true;
                Log.Write("Startmenü-Suche, neue Fenster: " + (fresh.Count == 0 ? "keine" :
                    string.Join(" | ", fresh.Select(h => $"{Win.ClassName(h)} \"{Win.Title(h)}\" {Win.ExeName(h)} {Win.Rect(h)}"))));
            }

            if (main == IntPtr.Zero)
            {
                // Menü wieder zu (oder nie gefunden) → aufhören
                if (seen || ticks > 70) { timer.Stop(); timer.Dispose(); }
                return;
            }
            seen = true;

            var r = Win.Rect(main);
            int x = Math.Max(clamp.Left, Math.Min(anchor.Left, clamp.Right - r.Width));
            int y = barTop - r.Height;
            if (r.X != x || r.Y != y)
            {
                // Begleitfenster (Benutzerbild, Dialog-Hülle) gleich mit verschieben
                int dx = x - r.X, dy = y - r.Y;
                foreach (var c in companions)
                {
                    var cr = Win.Rect(c);
                    if (!Rectangle.Inflate(r, R(80), R(80)).IntersectsWith(cr)) continue;
                    Native.SetWindowPos(c, IntPtr.Zero, cr.X + dx, cr.Y + dy, 0, 0,
                        Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                }
                bool ok = Native.SetWindowPos(main, IntPtr.Zero, x, y, 0, 0,
                    Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                if (ticks < 80 && !ok) Log.Write($"Startmenü verschieben fehlgeschlagen ({Win.ClassName(main)})");
            }
            if (ticks > 2000) { timer.Stop(); timer.Dispose(); } // Sicherheitsgrenze (~30 s)
        };
        timer.Start();
    }

    private void ToggleFlyout()
    {
        if (!_tray.Running)
        {
            TrayToggleRequested?.Invoke(); // Ersatz: Windows-Taskleiste kurz zeigen
            return;
        }
        if (_flyout.Visible) _flyout.Hide();
        else
        {
            _thumbs.HideNow();
            _flyout.ShowAt(RectangleToScreen(_chevron) with { Y = Top, Height = 0 }, _s);
            _popupTimer.Start();
        }
        Invalidate();
    }

    private void ClickGroup(Group g)
    {
        if (g.Windows.Count == 0)
        {
            Launch(g);
            return;
        }
        if (g.Windows.Count == 1)
        {
            var h = g.Windows[0];
            if (h == _lastForeground && !Native.IsIconic(h))
            {
                Native.ShowWindow(h, Native.SW_MINIMIZE);
                _lastForeground = IntPtr.Zero;
            }
            else
            {
                Win.Activate(h);
                _lastForeground = h;
            }
        }
        else
        {
            int i = g.Windows.IndexOf(_lastForeground);
            IntPtr next = i >= 0
                ? g.Windows[(i + 1) % g.Windows.Count]
                : _recent.FirstOrDefault(r => g.Windows.Contains(r));
            if (next == IntPtr.Zero) next = g.Windows[0];
            Win.Activate(next);
            _lastForeground = next;
        }
        Invalidate();
    }

    private static void Launch(Group g, bool admin = false)
    {
        try
        {
            string? target = g.Pin?.Launch
                             ?? (g.Aumid != null ? Pins.AppsFolderPrefix + g.Aumid : g.ExePath);
            if (target == null) return;
            // Store-Apps lassen sich nicht als Administrator starten
            if (admin && !target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Verb = "runas" });
            else
                Win.Open(target);
        }
        catch { /* Start fehlgeschlagen oder Admin-Abfrage abgelehnt */ }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint type, string name, string? page);

    private static void ShowInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write("Speicherort öffnen: " + ex.Message); }
    }

    private void ShowProperties(string path)
    {
        try { SHObjectProperties(Handle, 2 /*SHOP_FILEPATH*/, path, null); }
        catch (Exception ex) { Log.Write("Eigenschaften: " + ex.Message); }
    }

    /// <summary>„Task beenden“ wie in Windows 11: Prozess(e) der Fenster sofort beenden, auch wenn sie hängen.</summary>
    private static void EndTask(List<IntPtr> windows)
    {
        foreach (var pid in windows.Select(Win.Pid).Distinct())
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                if (p.Id == Environment.ProcessId) continue;
                Log.Write($"Task beenden: {p.ProcessName} ({pid})");
                p.Kill();
            }
            catch (Exception ex)
            {
                Log.Write($"Task beenden fehlgeschlagen ({pid}): {ex.Message}");
            }
        }
    }

    /// <summary>Mittelklick: Fenster schließen – bei mehreren das zuletzt aktive.</summary>
    private void CloseGroupWindow(Group g)
    {
        if (g.Windows.Count == 0) return;
        var fg = Native.GetForegroundWindow();
        var h = g.Windows.Contains(fg) ? fg : g.Windows.Contains(_lastForeground) ? _lastForeground : g.Windows[0];
        Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Hälfte dieser Leiste bis zum oberen Bildschirmrand – dort öffnen Menüs und Flyouts.</summary>
    private Rectangle PopupClamp()
    {
        int top = Screen.FromControl(this).Bounds.Top;
        return Bounds with { Y = top, Height = Bottom - top };
    }

    private void OpenWindowsStart()
    {
        Win.Tap(Native.VK_LWIN);
        MoveStartMenuSoon();
    }

    /// <summary>Eigenes Startmenü über dem Startknopf dieser Leiste öffnen/schließen.</summary>
    public void ToggleStart()
    {
        if (_startMenu == null)
        {
            _startMenu = new StartMenu(_cfg);
            _startMenu.WindowsStartRequested += OpenWindowsStart;
        }
        if (_startMenu.Visible || _startMenu.JustClosed) { _startMenu.CloseFlyout(); return; }
        HidePopups();
        _ = _startMenu.ShowAtAsync(RectangleToScreen(_start), Top, PopupClamp(), _s);
    }

    public void CloseStart() => _startMenu?.CloseFlyout();

    private void ToggleSound()
    {
        if (_sound.Visible || _sound.JustClosed) { _sound.CloseFlyout(); return; }
        HidePopups();
        _ = _sound.ShowAtAsync(RectangleToScreen(_system), Top, PopupClamp(), _s);
    }

    /// <summary>Lautsprecher-Symbol passend zur Lautstärke (Windows meldet Änderungen selbst).</summary>
    public void UpdateVolume()
    {
        var glyph = Audio.Glyph(Audio.Get());
        if (glyph == _volumeGlyph) return;
        _volumeGlyph = glyph;
        Invalidate(_system);
    }

    private int _statsWidth;

    /// <summary>Sichtbare Zeilen der Systemanzeige (max. 2).</summary>
    private List<StatRow> StatRows() =>
        _cfg().StatRows.Where(r => r.Name.Length > 0 || r.A.Length > 0 || r.B.Length > 0).Take(2).ToList();

    private static (string values, float? temp) RowValues(StatRow r)
    {
        var a = SysStats.Format(r.A);
        var b = SysStats.Format(r.B);
        var text = string.Join("  ", new[] { a.text, b.text }.Where(t => t.Length > 0));
        float? temp = a.temp is { } x && b.temp is { } y ? Math.Max(x, y) : a.temp ?? b.temp;
        return (text, temp);
    }

    /// <summary>Benötigte Breite – Ziffern als „8“ gemessen, damit die Anzeige nicht bei jedem Wert springt.</summary>
    private int NeededStatsWidth()
    {
        int w = R(40);
        foreach (var r in StatRows())
        {
            var vals = RowValues(r).values;
            var template = new string(vals.Select(c => char.IsDigit(c) ? '8' : c).ToArray());
            if (template.Length < 9) template = template.PadLeft(9, '8');
            int need = TextRenderer.MeasureText(r.Name + "  " + template, _clockFont).Width + R(14);
            w = Math.Max(w, need);
        }
        return w;
    }

    private void DrawStats(Graphics g)
    {
        DrawButton(g, _stats, new Hit(Part.Stats), false);
        var rows = StatRows();
        int lh = R(16), pad = R(7);
        using var gray = new SolidBrush(Color.FromArgb(175, 175, 180));
        for (int i = 0; i < rows.Count; i++)
        {
            int y = rows.Count == 1 ? _stats.Y + (_stats.Height - lh) / 2
                                    : _stats.Y + _stats.Height / 2 - lh + i * lh;
            var r = new Rectangle(_stats.X + pad, y, _stats.Width - 2 * pad, lh);
            var (values, temp) = RowValues(rows[i]);
            if (rows[i].Name.Length > 0) Txt.Draw(g, rows[i].Name, _clockFont, gray, r, Fx.LeftEllipsis);
            using var b = new SolidBrush(TempColor(temp));
            Txt.Draw(g, values, _clockFont, b, r, RightAligned);
        }
    }

    private static Color TempColor(float? t) =>
        t >= 90 ? Color.FromArgb(255, 110, 100) : t >= 80 ? Color.FromArgb(255, 180, 80) : Color.White;

    private string StatsTooltip()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var r in StatRows()) sb.AppendLine($"{r.Name}: {RowValues(r).values}");
        sb.Append($"RAM: {SysStats.Format("ram.load").text}");
        if (!SysStats.HwRegistryFound && !SysStats.HwInfoFound)
            sb.Append(L.T("\nCPU-Temperatur: in HWiNFO beim Sensor „Report value in Gadget“ aktivieren",
                          "\nCPU temperature: enable \"Report value in Gadget\" for the sensor in HWiNFO"));
        sb.Append(L.T("\nKlick: Task-Manager", "\nClick: Task Manager"));
        return sb.ToString();
    }

    /// <summary>Einstellungen geändert (z. B. Systemanzeige an/aus) → neu anordnen.</summary>
    public void ApplySettings()
    {
        if (!Visible) return;
        Relayout();
        Invalidate();
    }

    /// <summary>Neue Messwerte → nur die Anzeige neu zeichnen, wenn sich etwas geändert hat.</summary>
    public void UpdateStats()
    {
        if (_stats.IsEmpty || !Visible) return;
        int need = NeededStatsWidth();
        if (need > _statsWidth || need < _statsWidth - R(16))
        {
            Relayout();
            Invalidate();
            return;
        }
        var text = string.Concat(StatRows().Select(r => RowValues(r).values));
        if (text == _statsText) return;
        _statsText = text;
        Invalidate(_stats);
    }

    /// <summary>Anzahl verbundener Netzlaufwerke (höchstens alle 20 Sekunden neu gelesen).</summary>
    private static int DriveCount()
    {
        if (_driveCount < 0 || (DateTime.UtcNow - _driveCheck).TotalSeconds > 20)
        {
            _driveCheck = DateTime.UtcNow;
            try { _driveCount = Net.MappedDrives().Count; } catch { _driveCount = 0; }
        }
        return _driveCount;
    }

    /// <summary>Netzlaufwerke dazugekommen/weggefallen → Symbol ein-/ausblenden.</summary>
    public void CheckDrives()
    {
        if (!Visible) return;
        int before = _driveCount;
        if ((DriveCount() > 0) != (before > 0)) { Relayout(); Invalidate(); }
    }

    private int BadgeWidth() => Notes.Count > 0 ? R(24) : 0;

    /// <summary>Zahl der Mitteilungen geändert → Uhr-Bereich neu anordnen.</summary>
    public void NotesChanged()
    {
        if (!Visible) return;
        Relayout();
        Invalidate();
    }

    private void ToggleCalendar()
    {
        if (_calendar.Visible || _calendar.JustClosed) { _calendar.CloseFlyout(); return; }
        HidePopups();
        _ = _calendar.ShowAtAsync(RectangleToScreen(_clock), Top, PopupClamp(), _s);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_system.Contains(e.Location))
        {
            Audio.Step(e.Delta / 120);
            UpdateVolume();
        }
    }

    private void ShowMenu(IEnumerable<MenuPopup.Item> items)
    {
        _thumbs.HideNow();
        if (_flyout.Visible) _flyout.Hide();
        _menu.ShowAt(items, Cursor.Position, Top, Bounds with { Y = Screen.FromControl(this).Bounds.Top,
            Height = Bottom - Screen.FromControl(this).Bounds.Top }, _s);
    }

    /// <summary>Rechtsklick auf freie Fläche: wie Windows 11 (Task-Manager, Taskleisteneinstellungen) + SplitDesk.</summary>
    private void ShowBarMenu()
    {
        ShowMenu(new[]
        {
            new MenuPopup.Item { Text = "Task-Manager", Glyph = "\uE9D9", Click = () => Start("taskmgr.exe") },
            new MenuPopup.Item { Text = L.T("Taskleisteneinstellungen", "Taskbar settings"), Glyph = "\uE713", Click = () => Start("ms-settings:taskbar") },
            MenuPopup.Item.Sep(),
            new MenuPopup.Item { Text = L.T("SplitDesk-Einstellungen", "SplitDesk settings"), Icon = SplitDeskIcon(), Click = () => SettingsRequested?.Invoke() },
            new MenuPopup.Item { Text = L.T("Windows-Taskleiste verwenden", "Use Windows taskbar"), Glyph = "\uE7C4", Click = () => UseWindowsTaskbarRequested?.Invoke() },
        });
    }

    private Bitmap? _splitDeskIcon;
    private Bitmap SplitDeskIcon()
    {
        if (_splitDeskIcon != null) return _splitDeskIcon;
        return _splitDeskIcon = AppIcon.AsBitmap(32);
    }

    private static void Start(string target)
    {
        Win.Open(target);
    }

    /// <summary>Rechtsklick auf ein App-Symbol: offene Fenster, App starten, Anheften, Andocken, Schließen.</summary>
    private void ShowGroupMenu(Group g)
    {
        var items = new List<MenuPopup.Item>();

        if (g.Windows.Count > 0)
        {
            items.Add(MenuPopup.Item.Head(g.Windows.Count > 1 ? L.T("Geöffnete Fenster", "Open windows") : L.T("Geöffnetes Fenster", "Open window")));
            foreach (var h in g.Windows.Take(10))
            {
                var hwnd = h;
                items.Add(new MenuPopup.Item { Text = Win.Title(h), Glyph = "\uE737", Click = () => Win.Activate(hwnd) });
            }
            items.Add(MenuPopup.Item.Sep());
        }

        var program = new MenuPopup.Item
        {
            Text = string.IsNullOrWhiteSpace(g.Name) ? L.T("Neu öffnen", "Open new") : g.Name,
            Icon = g.Icon,
            Glyph = "\uE737",
            Bold = false,
            Click = () => Launch(g),
        };
        items.Add(program);

        // Programmdatei (für Admin-Start, Speicherort, Eigenschaften)
        string? file = g.Pin?.Target is { Length: > 0 } pt && File.Exists(pt) ? pt
                     : g.ExePath is { } ep && File.Exists(ep) ? ep : null;
        string? propsFile = g.Pin?.Launch is { } pl && pl.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(pl) ? pl : file;
        bool store = file == null || Pins.IsPackagedPath(file);

        if (!store)
            items.Add(new MenuPopup.Item { Text = L.T("Als Administrator ausführen", "Run as administrator"), Glyph = "\uE7EF", Click = () => Launch(g, admin: true) });
        if (file != null)
            items.Add(new MenuPopup.Item { Text = L.T("Dateispeicherort öffnen", "Open file location"), Glyph = "\uE838", Click = () => ShowInExplorer(file) });
        if (propsFile != null)
            items.Add(new MenuPopup.Item { Text = L.T("Eigenschaften", "Properties"), Glyph = "\uE946", Click = () => ShowProperties(propsFile) });

        // Rechtsklick auf den Programmnamen: kleines Menü zur Datei, wie bei der Windows-Taskleiste
        var details = items.SkipWhile(i => i != program).Skip(1)
            .Select(i => new MenuPopup.Item { Text = i.Text, Glyph = i.Glyph, Click = i.Click }).ToList();
        if (details.Count > 0)
        {
            details.Insert(0, new MenuPopup.Item { Text = L.T("Öffnen", "Open"), Glyph = "\uE8A7", Click = program.Click });
            program.Sub = details;
        }

        if (g.Pin != null)
            items.Add(new MenuPopup.Item { Text = L.T("Von Taskleiste lösen", "Unpin from taskbar"), Glyph = "\uE77A", Click = () => Unpin(g) });
        else if (g.ExePath != null || g.Aumid != null)
            items.Add(new MenuPopup.Item { Text = L.T("An Taskleiste anheften", "Pin to taskbar"), Glyph = "\uE718", Click = () => PinGroup(g) });

        if (g.Windows.Count > 0)
        {
            var target = _recent.FirstOrDefault(r => g.Windows.Contains(r));
            if (target == IntPtr.Zero) target = g.Windows[0];
            var windows = g.Windows.ToList();
            items.Add(MenuPopup.Item.Sep());
            items.Add(new MenuPopup.Item { Text = L.T("Links andocken", "Dock left"), Glyph = "\uE72B", Click = () => DockRequested?.Invoke(target, true) });
            items.Add(new MenuPopup.Item { Text = L.T("Rechts andocken", "Dock right"), Glyph = "\uE72A", Click = () => DockRequested?.Invoke(target, false) });
            items.Add(MenuPopup.Item.Sep());
            items.Add(new MenuPopup.Item { Text = L.T("Task beenden", "End task"), Glyph = "\uE74D", Click = () => EndTask(windows) });
            items.Add(new MenuPopup.Item
            {
                Text = windows.Count > 1 ? L.T("Alle Fenster schließen", "Close all windows") : L.T("Fenster schließen", "Close window"),
                Glyph = "\uE711",
                Click = () =>
                {
                    foreach (var h in windows) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                },
            });
        }

        ShowMenu(items);
        AddJumpList(g);
    }

    /// <summary>
    /// Sprungliste des Programms oben ins offene Menü einfügen, sobald sie geladen ist. Das Menü wächst nach oben,
    /// die übrigen Einträge bleiben also, wo sie sind.
    /// </summary>
    private async void AddJumpList(Group g)
    {
        try
        {
            int opened = _menu.Opened;
            var ids = new List<string>();
            void Id(string? id) { if (!string.IsNullOrEmpty(id)) ids.Add(id); }
            Id(g.Aumid);
            Id(g.Pin?.MatchAumid);
            if (g.Windows.Count > 0) Id(WinShell.GetAumid(g.Windows[0]));
            // Verknüpfungen mit Parametern (z. B. ein Spiel über steam.exe) sollen nicht die Liste von Steam bekommen
            var pinned = g.Pin?.MatchExe == null ? null : g.Pin.Target ?? g.Pin.Launch;
            var exes = new[] { g.ExePath, pinned }.OfType<string>()
                .Where(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool explorer = ids.Contains("Microsoft.Windows.Explorer", StringComparer.OrdinalIgnoreCase)
                || exes.Any(e => Path.GetFileName(e).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase));

            var sections = await JumpLists.LoadAsync(new JumpLists.Query(ids, exes, explorer));
            if (sections.Count == 0 || _menu.Opened != opened || !_menu.Visible) return;

            // Dateien öffnet das Programm selbst; Store-Apps, Explorer und Starthilfen (Discord: Update.exe) über Windows
            var exe = exes.FirstOrDefault();
            if (explorer || exe == null || Pins.IsPackagedPath(exe) || Path.GetFileName(exe).Equals("update.exe", StringComparison.OrdinalIgnoreCase)) exe = null;
            var items = new List<MenuPopup.Item>();
            foreach (var s in sections)
            {
                items.Add(MenuPopup.Item.Head(s.Title));
                foreach (var e in s.Entries)
                    items.Add(new MenuPopup.Item { Text = e.Text, Icon = e.Icon, Glyph = "\uE8A7", Click = () => JumpLists.Open(e, exe) });
            }
            items.Add(MenuPopup.Item.Sep());
            _menu.Prepend(items);
            if (Program.TestMode) Log.Write("TEST Sprungliste: " + string.Join(" | ", sections.Select(s => $"{s.Title}: {string.Join(", ", s.Entries.Select(e => e.Text))}")));
        }
        catch (Exception ex) { Log.WriteLimited("jumplist-menu", "Sprungliste: " + ex.Message); }
    }

    private void PinGroup(Group g)
    {
        var path = g.Aumid != null ? Pins.AppsFolderPrefix + g.Aumid : g.ExePath;
        if (path == null) return;
        var cfg = _cfg();
        if (!cfg.ExtraPins.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase)))
            cfg.ExtraPins.Add(new PinEntry { Path = path, Name = g.Name });
        PinsChanged?.Invoke();
        ReloadPins();
        RefreshWindows();
    }

    private void Unpin(Group g)
    {
        if (g.Pin == null) return;
        var cfg = _cfg();
        if (g.Pin.FromWindows)
        {
            if (!cfg.HiddenPins.Contains(g.Pin.Id, StringComparer.OrdinalIgnoreCase)) cfg.HiddenPins.Add(g.Pin.Id);
        }
        else
        {
            cfg.ExtraPins.RemoveAll(p => string.Equals(p.Path, g.Pin.Id, StringComparison.OrdinalIgnoreCase));
        }
        PinsChanged?.Invoke();
        ReloadPins();
        RefreshWindows();
    }

    // ---------------- Vorschaubilder / Flyout ----------------

    private void OpenThumbs(Group g, bool peek)
    {
        var anchor = RectangleToScreen(g.Bounds) with { Y = Top, Height = 0 };
        _thumbs.Open(g, g.Windows, g.Icon, anchor, Bounds, _s, Handle, peek, MediaMatcher(g));
    }

    /// <summary>
    /// Gehört eine Medien-Kennung zu dieser App? Je nach Programm ist das der Exe-Name („Spotify.exe“), die App-ID der
    /// Store-App oder eine eigene Kennung (Chrome, Firefox).
    /// </summary>
    private Func<string, bool> MediaMatcher(Group g)
    {
        var ids = new HashSet<string>();
        void Add(string? id) { if (!string.IsNullOrEmpty(id)) ids.Add(id.ToLowerInvariant()); }
        Add(g.Aumid);
        Add(g.Pin?.MatchAumid);
        foreach (var h in g.Windows) Add(WinShell.GetAumid(h));
        var path = g.Windows.Count > 0 ? Win.ProcessPath(Win.Pid(g.Windows[0])) : null;
        if (path != null && path.EndsWith("applicationframehost.exe", StringComparison.OrdinalIgnoreCase)) path = null;
        var exe = path == null ? "" : Path.GetFileName(path).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(exe);
        Add(path);
        Add(exe);
        Add(name);
        return id =>
        {
            id = id.ToLowerInvariant();
            if (id.Length == 0) return false;
            if (ids.Contains(id)) return true;
            if (exe.Length == 0) return false;
            if (id.EndsWith("\\" + exe) || id.StartsWith(name + ".") && !id.EndsWith(".exe")) return true; // z. B. „Chrome.UserData.Profile1“
            return exe == "firefox.exe" && id.Length == 16 && id.All(char.IsAsciiHexDigit);
        };
    }

    // ---------------- Dateien auf ein Symbol ziehen ----------------

    private Group? _dropGroup;
    private DateTime _dropSince, _dropLeft;
    private bool _dropDone;

    /// <summary>Liegt an diesem Bildschirmpunkt wirklich die Leiste oder ihre Vorschau (und nicht ein Spiel davor)?</summary>
    public bool OwnsPoint(Point p)
    {
        if (!Visible || !(Bounds.Contains(p) || _thumbs.Visible && _thumbs.Bounds.Contains(p))) return false;
        var h = Native.WindowFromPoint(p);
        return h == Handle || _thumbs.IsHandleCreated && h == _thumbs.Handle;
    }

    public void DragHover(Point p)
    {
        _dropLeft = default;
        if (_thumbs.Visible && _thumbs.Bounds.Contains(p))
        {
            if (_thumbs.DragHover(p) is var w && w != IntPtr.Zero)
            {
                _thumbs.HideNow();
                BringForDrop(w);
            }
            return;
        }
        var hit = HitTest(PointToClient(p));
        if (!ReferenceEquals(hit.Group, _dropGroup))
        {
            _dropGroup = hit.Group;
            _dropSince = DateTime.UtcNow;
            _dropDone = false;
            _hover = hit.Group != null ? hit : default;
            if (_thumbs.Visible && !ReferenceEquals(_thumbs.Group, hit.Group)) _thumbs.HideNow();
            Invalidate();
        }
        if (_dropGroup is not { Windows.Count: > 0 } g || _dropDone || (DateTime.UtcNow - _dropSince).TotalMilliseconds < 500) return;
        _dropDone = true;
        if (g.Windows.Count == 1) BringForDrop(g.Windows[0]);
        else OpenThumbs(g, peek: false); // mehrere Fenster: auf dem Vorschaubild weiter warten
    }

    /// <summary>Maus hat die Leiste verlassen oder losgelassen. false = noch kurz warten (Weg zu den Vorschaubildern).</summary>
    public bool DragLeave()
    {
        if (_dropLeft == default) _dropLeft = DateTime.UtcNow;
        if (_thumbs.Visible && (DateTime.UtcNow - _dropLeft).TotalMilliseconds < 400) return false;
        _dropLeft = default;
        _dropGroup = null;
        _hover = default;
        _thumbs.HideNow();
        Invalidate();
        return true;
    }

    /// <summary>
    /// Fenster nach vorne holen, ohne das laufende Ziehen zu stören. Windows verweigert den Vordergrund dabei oft –
    /// zum Ablegen reicht es, wenn das Fenster sichtbar oben liegt.
    /// </summary>
    private void BringForDrop(IntPtr h)
    {
        if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        if ((Win.ExStyle(h) & Native.WS_EX_TOPMOST) == 0)
        {
            Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
            Native.SetWindowPos(h, Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        }
        Native.SetForegroundWindow(h);
        _lastForeground = h;
        Log.Write($"Ziehen über die Leiste: {Win.ExeName(h)} nach vorne geholt");
    }

    private void OnPopupTimer()
    {
        var p = Cursor.Position;

        if (_flyout.Visible)
        {
            bool down = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (down && !_flyout.Bounds.Contains(p) && !RectangleToScreen(_chevron).Contains(p))
            {
                _flyout.Hide();
                Invalidate();
            }
        }

        if (_thumbs.Visible && _thumbs.Bounds.Contains(p))
        {
            _leaveSince = null;
            return;
        }

        var local = PointToClient(p);
        var hit = ClientRectangle.Contains(local) ? HitTest(local) : default;
        if (hit.Group is { Windows.Count: > 0 } g && !_flyout.Visible && _pressed.Part == Part.None && !_menu.Visible)
        {
            _leaveSince = null;
            if (_thumbs.Visible && ReferenceEquals(_thumbs.Group, g)) return;
            if (_thumbs.Visible || (ReferenceEquals(_hoverCandidate, g) && (DateTime.UtcNow - _hoverSince).TotalMilliseconds >= 450))
            {
                OpenThumbs(g, _cfg().PeekPreview);
            }
            else if (!ReferenceEquals(_hoverCandidate, g))
            {
                _hoverCandidate = g;
                _hoverSince = DateTime.UtcNow;
            }
            return;
        }

        _hoverCandidate = null;
        if (_thumbs.Visible)
        {
            _leaveSince ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - _leaveSince.Value).TotalMilliseconds > 300) _thumbs.HideNow();
        }
        if (!_thumbs.Visible && !_flyout.Visible && _hoverCandidate == null) _popupTimer.Stop();
    }

    // ---------------- Nachrichten ----------------

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY)
        {
            HotkeyPressed?.Invoke(m.WParam.ToInt32());
            return;
        }
        if (_taskbarCreatedMsg != 0 && m.Msg == (int)_taskbarCreatedMsg)
            ExplorerRestarted?.Invoke();
        if (_shellHookMsg != 0 && m.Msg == (int)_shellHookMsg)
            OnShellHook(m.WParam.ToInt64(), m.LParam);
        base.WndProc(ref m);
    }

    private void OnShellHook(long code, IntPtr hwnd)
    {
        const long HSHELL_WINDOWCREATED = 1, HSHELL_WINDOWDESTROYED = 2, HSHELL_WINDOWACTIVATED = 4,
            HSHELL_REDRAW = 6, HSHELL_RUDEAPPACTIVATED = 0x8004, HSHELL_FLASH = 0x8006;
        switch (code)
        {
            case HSHELL_FLASH:
                if (hwnd != _lastForeground) _flashing.Add(hwnd);
                Invalidate();
                break;
            case HSHELL_WINDOWACTIVATED:
            case HSHELL_RUDEAPPACTIVATED:
                _flashing.Remove(hwnd);
                Invalidate();
                break;
            case HSHELL_WINDOWCREATED:
            case HSHELL_WINDOWDESTROYED:
            case HSHELL_REDRAW:
                // gleich aktualisieren statt auf den Takt zu warten – kurz gebündelt, denn manche Programme
                // ändern ihren Titel mehrmals pro Sekunde (jede Änderung meldet Windows einzeln)
                Win.InvalidateAppWindows();
                if (IsHandleCreated && Visible && !_refreshTimer.Enabled) _refreshTimer.Start();
                break;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Relayout();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!AllowClose && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; // kein Alt+F4
        else if (IsHandleCreated) DeregisterShellHookWindow(Handle);
        base.OnFormClosing(e);
    }
}
