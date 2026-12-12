using System.Diagnostics;

namespace SplitDesk;

/// <summary>Alle startbaren Programme: Verknüpfungen aus dem Startmenü + Store-Apps. Wird einmal im Hintergrund geladen.</summary>
internal static class AppCatalog
{
    /// <summary>Keys: zusätzliche Suchbegriffe (z. B. Exe-Name „cmd“ für „Eingabeaufforderung“).</summary>
    public sealed record Entry(string Name, string Launch, string Keys = "");

    private static Task<List<Entry>>? _load;
    private static DateTime _loadedAt;

    public static Task<List<Entry>> GetAsync()
    {
        // nach 10 Minuten neu einlesen (neu installierte Programme)
        if (_load == null || (_load.IsCompleted && (DateTime.UtcNow - _loadedAt).TotalMinutes > 10))
        {
            _loadedAt = DateTime.UtcNow;
            _load = Task.Run(Load);
        }
        return _load;
    }

    private static List<Entry> Load()
    {
        var byName = new Dictionary<string, Entry>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                     Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                 })
        {
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(lnk);
                    var n = name.ToLowerInvariant();
                    if (n.Contains("uninstall") || n.Contains("deinstall") || n.Contains("uninst") || n.Contains("readme")) continue;
                    string keys = "";
                    try
                    {
                        var (target, _) = WinShell.ResolveLnk(lnk);
                        if (!string.IsNullOrEmpty(target)) keys = Path.GetFileNameWithoutExtension(target);
                    }
                    catch { }
                    byName.TryAdd(name, new Entry(name, lnk, keys));
                }
            }
            catch { }
        }

        try
        {
            var pm = new Windows.Management.Deployment.PackageManager();
            foreach (var pkg in pm.FindPackagesForUser(string.Empty))
            {
                try
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage) continue;
                    foreach (var app in pkg.GetAppListEntries())
                    {
                        var name = app.DisplayInfo?.DisplayName;
                        if (string.IsNullOrWhiteSpace(name) || name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) continue;
                        byName.TryAdd(name, new Entry(name, Pins.AppsFolderPrefix + app.AppUserModelId,
                            pkg.Id.Name.Split('.').Last()));
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Write("Store-Apps lesen: " + ex.Message);
        }

        return byName.Values.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Windows-Werkzeuge für die Suche (cmd, regedit, Dienste …) – liegen oft nicht als Verknüpfung vor.</summary>
    public static readonly List<Entry> Tools = BuildTools();

    private static List<Entry> BuildTools()
    {
        var sys = Environment.SystemDirectory;
        var list = new List<Entry>();
        void Add(string de, string en, string file, string keys)
        {
            var path = Path.Combine(sys, file);
            if (File.Exists(path)) list.Add(new Entry(L.T(de, en), path, Path.GetFileNameWithoutExtension(file) + " " + keys));
        }
        Add("Eingabeaufforderung", "Command Prompt", "cmd.exe", "command prompt konsole console terminal dos");
        Add("Windows PowerShell", "Windows PowerShell", @"WindowsPowerShell\v1.0\powershell.exe", "ps shell terminal");
        Add("Registrierungs-Editor", "Registry Editor", "regedit.exe", "registry registrierung");
        Add("Editor", "Notepad", "notepad.exe", "notepad text");
        Add("Dienste", "Services", "services.msc", "services");
        Add("Datenträgerverwaltung", "Disk Management", "diskmgmt.msc", "disk partition festplatte");
        Add("Ereignisanzeige", "Event Viewer", "eventvwr.msc", "event log ereignis");
        Add("Geräte-Manager", "Device Manager", "devmgmt.msc", "device treiber driver");
        Add("Systemkonfiguration", "System Configuration", "msconfig.exe", "msconfig boot");
        Add("Remotedesktopverbindung", "Remote Desktop Connection", "mstsc.exe", "rdp remote");
        Add("Ressourcenmonitor", "Resource Monitor", "resmon.exe", "resmon ressourcen");
        Add("Systeminformationen", "System Information", "msinfo32.exe", "msinfo system info");
        Add("Task-Manager", "Task Manager", "taskmgr.exe", "taskmgr prozesse processes");
        Add("Systemsteuerung", "Control Panel", "control.exe", "control panel");
        Add("Datenträgerbereinigung", "Disk Cleanup", "cleanmgr.exe", "cleanmgr aufräumen cleanup");
        Add("Aufgabenplanung", "Task Scheduler", "taskschd.msc", "taskschd scheduler");
        return list;
    }

    /// <summary>Befehl wie bei Win+R finden (z. B. „wt“, „code“) – voller Pfad oder null.</summary>
    public static string? FindCommand(string cmd)
    {
        if (cmd.Length == 0 || cmd.Contains(' ') || cmd.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var exts = Path.HasExtension(cmd) ? new[] { "" } : new[] { ".exe", ".msc", ".cpl", ".bat", ".cmd" };
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Prepend(Environment.SystemDirectory)
            .Append(Environment.GetFolderPath(Environment.SpecialFolder.Windows))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps"));
        foreach (var d in dirs)
            foreach (var e in exts)
            {
                try
                {
                    var p = Path.Combine(d.Trim(), cmd + e);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        return null;
    }

    public static void Launch(string target, bool admin = false)
    {
        try
        {
            if (admin)
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Verb = "runas" });
            else
                Win.Open(target);
        }
        catch (Exception ex)
        {
            Log.Write($"Start fehlgeschlagen ({target}): {ex.Message}");
        }
    }
}

/// <summary>
/// Eigenes Startmenü im klassischen Stil: links angeheftete Programme / alle Programme / Suchergebnisse,
/// rechts Ordner und System, unten Suche. Öffnet sich über dem angeklickten Startknopf.
/// </summary>
internal sealed class StartMenu : BarFlyout
{
    private enum Mode { Pins, All, Search }

    private sealed class Row
    {
        public string Name = "";
        public string Launch = "";
        public string? Glyph;     // statt Programmsymbol
        public bool Pinned;
        public bool IsWindowsSearch;
        public bool IsSetting;
    }

    private sealed record Side(string Text, string? Glyph, Action Run);

    private readonly Func<AppConfig> _cfg;
    private readonly MenuPopup _menu = new();
    private readonly Dictionary<string, Bitmap?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private List<AppCatalog.Entry> _all = new();

    private Mode _mode = Mode.Pins;
    private string _query = "";
    private int _sel = -1, _scroll, _hover = -1, _hoverSide = -1;
    private bool _power;
    private List<Row> _rows = new();

    // Layout
    private Rectangle _left, _right, _winStart, _list, _allBtn, _search, _powerBtn;
    private readonly List<Rectangle> _rowRects = new();
    private readonly List<Rectangle> _sideRects = new();
    private List<Side?> _side = new();
    private int _visibleRows;
    private Font _itemFont = new("Segoe UI", 14f, GraphicsUnit.Pixel);
    private Font _icon24 = new("Segoe MDL2 Assets", 20f, GraphicsUnit.Pixel);

    // Ziehen zum Sortieren
    private int _pressRow = -1, _dropAt = -1;
    private Point _pressAt;
    private bool _dragging;

    /// <summary>„Windows-Startmenü“ gewählt.</summary>
    public event Action? WindowsStartRequested;

    public StartMenu(Func<AppConfig> cfg)
    {
        _cfg = cfg;
    }

    protected override bool KeepOpen => _menu.Visible;
    protected override bool AlignLeft => true; // wie Windows: links bündig mit dem Startknopf

    public async Task ShowAtAsync(Rectangle anchor, int barTop, Rectangle clamp, float s)
    {
        ScaleFonts(s);
        _itemFont.Dispose();
        _itemFont = new Font(Big.FontFamily, MathF.Round(13f * s), GraphicsUnit.Pixel);
        _icon24.Dispose();
        _icon24 = new Font(Glyph16.FontFamily, MathF.Round(20f * s), GraphicsUnit.Pixel);

        _mode = Mode.Pins;
        _query = "";
        _sel = -1;
        _scroll = 0;
        _power = false;
        EnsurePins();
        BuildRows();
        BuildSide();

        // Breite fest, Zeilen = Platz für 12 Programme
        int w = R(470), h = R(16) + R(44) + R(10) + 12 * R(40) + R(10) + R(36) + R(10) + R(36) + R(14);
        // Größe und Platz vor dem Anzeigen festlegen, damit nichts aufblitzt
        PlaceAbove(anchor, barTop, clamp, new Size(w, h));
        Arrange();
        ShowAbove(anchor, barTop, clamp, new Size(w, h));
        Invalidate();

        _all = await AppCatalog.GetAsync();
        if (RepairPins()) { BuildRows(); Invalidate(); }
        else if (_mode != Mode.Pins) { BuildRows(); Invalidate(); }
    }

    // ---------------- Daten ----------------

    private void EnsurePins()
    {
        var cfg = _cfg();
        if (cfg.StartPins != null) return;
        // beim ersten Mal die angehefteten Programme der Taskleiste übernehmen
        cfg.StartPins = Pins.Load(cfg)
            .Where(p => p.Launch.Length > 0)
            .Select(p => new PinEntry { Path = p.Launch, Name = p.Name })
            .ToList();
        cfg.Save();
    }

    /// <summary>
    /// Angeheftete Einträge reparieren: Store-Apps mit Versionsordner → feste App-ID; Verknüpfungen, die es nicht
    /// mehr gibt (z. B. von der Taskleiste gelöst) → gleichnamiges Programm aus „Alle Programme“.
    /// </summary>
    private bool RepairPins()
    {
        var cfg = _cfg();
        if (cfg.StartPins == null) return false;
        bool changed = false;
        foreach (var p in cfg.StartPins)
        {
            string? fixedPath = null;
            if (Pins.IsPackagedPath(p.Path) && !File.Exists(p.Path))
                fixedPath = Pins.PackagedLaunch(p.Path);
            else if (Path.IsPathRooted(p.Path) && !File.Exists(p.Path) && !Directory.Exists(p.Path))
                fixedPath = _all.FirstOrDefault(e => e.Name.Equals(p.Name, StringComparison.CurrentCultureIgnoreCase))?.Launch;
            if (fixedPath == null || fixedPath == p.Path) continue;
            Log.Write($"Startmenü-Pin repariert: {p.Path} → {fixedPath}");
            p.Path = fixedPath;
            changed = true;
        }
        if (changed) cfg.Save();
        return changed;
    }

    private void BuildRows()
    {
        var cfg = _cfg();
        var pins = cfg.StartPins ?? new();
        var pinned = new HashSet<string>(pins.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
        _rows = _mode switch
        {
            Mode.Pins => pins.Select(p => new Row { Name = p.Name, Launch = p.Path, Pinned = true }).ToList(),
            Mode.All => _all.Select(e => new Row { Name = e.Name, Launch = e.Launch, Pinned = pinned.Contains(e.Launch) }).ToList(),
            _ => Search(_query, pinned),
        };
        if (_rows.Count == 0 && _mode == Mode.All)
            _rows.Add(new Row { Name = L.T("Wird geladen …", "Loading …"), Glyph = "" });
        _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _rows.Count - Math.Max(1, _visibleRows)));
        if (_mode == Mode.Search) _sel = _rows.Count > 0 ? 0 : -1;
    }

    private List<Row> Search(string q, HashSet<string> pinned)
    {
        q = q.Trim();
        var list = new List<Row>();
        if (q.Length == 0) return list;

        // Punkte: 0 Anfang des Namens, 1 Wortanfang oder Suchbegriff (z. B. „cmd“), 2 Anfangsbuchstaben („vsc“), 3 enthalten
        static int Score(string name, string keys, string q)
        {
            const StringComparison ci = StringComparison.CurrentCultureIgnoreCase;
            if (name.StartsWith(q, ci)) return 0;
            var words = name.Split(' ', '-', '.', '_', '(', ')');
            if (words.Any(w => w.StartsWith(q, ci))) return 1;
            if (keys.Split(' ').Any(k => k.StartsWith(q, ci))) return 1;
            if (q.Length >= 2)
            {
                var initials = string.Concat(words.Where(w => w.Length > 0).Select(w => w[0]));
                if (initials.StartsWith(q, ci)) return 2;
            }
            return name.Contains(q, ci) || keys.Contains(q, ci) ? 3 : -1;
        }

        var pool = _all.Concat(AppCatalog.Tools.Where(t => !_all.Any(a => a.Name.Equals(t.Name, StringComparison.CurrentCultureIgnoreCase))));
        var apps = pool.Select(e => (e, s: Score(e.Name, e.Keys, q))).Where(x => x.s >= 0)
            .OrderBy(x => x.s).ThenBy(x => x.e.Name.Length).Take(9)
            .Select(x => new Row { Name = x.e.Name, Launch = x.e.Launch, Pinned = pinned.Contains(x.e.Launch) })
            .ToList();
        var settings = SettingsPages.Select(p => (p, s: Score(p.name, "", q))).Where(x => x.s >= 0)
            .OrderBy(x => x.s).Take(3)
            .Select(x => new Row { Name = x.p.name, Launch = x.p.uri, Glyph = "\uE713", IsSetting = true });
        list.AddRange(apps);
        list.AddRange(settings);

        // wie Win+R: „wt“, „code“, „cmd“ … direkt ausführen
        if (AppCatalog.FindCommand(q) is { } cmd && !apps.Any(a => a.Launch.Equals(cmd, StringComparison.OrdinalIgnoreCase)))
            list.Add(new Row { Name = L.T($"Ausführen: {q}", $"Run: {q}"), Launch = cmd, Glyph = "\uE756" });

        list.Add(new Row
        {
            Name = L.T($"In Windows suchen: „{q}“", $"Search Windows: \"{q}\""),
            Launch = q, Glyph = "\uE721", IsWindowsSearch = true,
        });
        return list;
    }

    private static readonly (string name, string uri)[] SettingsPages =
    {
        (L.T("Anzeige", "Display"), "ms-settings:display"),
        (L.T("Sound", "Sound"), "ms-settings:sound"),
        (L.T("Bluetooth & Geräte", "Bluetooth & devices"), "ms-settings:bluetooth"),
        (L.T("Netzwerk & Internet", "Network & internet"), "ms-settings:network"),
        (L.T("Hintergrund", "Background"), "ms-settings:personalization-background"),
        (L.T("Farben", "Colors"), "ms-settings:colors"),
        (L.T("Taskleiste", "Taskbar"), "ms-settings:taskbar"),
        (L.T("Apps & Features", "Installed apps"), "ms-settings:appsfeatures"),
        (L.T("Standard-Apps", "Default apps"), "ms-settings:defaultapps"),
        (L.T("Autostart", "Startup apps"), "ms-settings:startupapps"),
        (L.T("Konten", "Accounts"), "ms-settings:accounts"),
        (L.T("Datum & Uhrzeit", "Date & time"), "ms-settings:dateandtime"),
        (L.T("Spiele / Game Mode", "Gaming / Game Mode"), "ms-settings:gaming-gamemode"),
        (L.T("Datenschutz", "Privacy"), "ms-settings:privacy"),
        (L.T("Windows Update", "Windows Update"), "ms-settings:windowsupdate"),
        (L.T("Energie & Akku", "Power & battery"), "ms-settings:powersleep"),
        (L.T("Speicher", "Storage"), "ms-settings:storagesense"),
        (L.T("Maus", "Mouse"), "ms-settings:mousetouchpad"),
        (L.T("Tastatur / Sprache", "Keyboard / language"), "ms-settings:regionlanguage"),
        (L.T("Benachrichtigungen", "Notifications"), "ms-settings:notifications"),
        (L.T("Grafik", "Graphics"), "ms-settings:display-advancedgraphics"),
        (L.T("Systemsteuerung", "Control Panel"), "control.exe"),
        (L.T("Geräte-Manager", "Device Manager"), "devmgmt.msc"),
        (L.T("Task-Manager", "Task Manager"), "taskmgr.exe"),
    };

    private void BuildSide()
    {
        void Shell(string target) { CloseFlyout(); AppCatalog.Launch(target); }
        string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

        if (!_power)
        {
            _side = new List<Side?>
            {
                new(Environment.UserName, "", () => Shell("ms-settings:yourinfo")),
                new(L.T("Dokumente", "Documents"), null, () => Shell(Folder(Environment.SpecialFolder.MyDocuments))),
                new(L.T("Bilder", "Pictures"), null, () => Shell(Folder(Environment.SpecialFolder.MyPictures))),
                new(L.T("Musik", "Music"), null, () => Shell(Folder(Environment.SpecialFolder.MyMusic))),
                new(L.T("Downloads", "Downloads"), null, () => Shell("shell:Downloads")),
                null,
                new(L.T("Dieser PC", "This PC"), null, () => Shell("shell:MyComputerFolder")),
                new(L.T("Einstellungen", "Settings"), null, () => Shell("ms-settings:")),
                new(L.T("Systemsteuerung", "Control Panel"), null, () => Shell("control.exe")),
                new(L.T("Task-Manager", "Task Manager"), null, () => Shell("taskmgr.exe")),
            };
        }
        else
        {
            static void Run(string exe, string args)
            {
                try { Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false }); }
                catch (Exception ex) { Log.Write("Energie: " + ex.Message); }
            }
            _side = new List<Side?>
            {
                new(L.T("‹ Zurück", "‹ Back"), null, () => { _power = false; BuildSide(); Arrange(); Invalidate(); }),
                null,
                new(L.T("Sperren", "Lock"), "", () => { CloseFlyout(); Native.LockWorkStation(); }),
                new(L.T("Abmelden", "Sign out"), "", () => { CloseFlyout(); Native.ExitWindowsEx(0, 0); }),
                new(L.T("Energie sparen", "Sleep"), "", () => { CloseFlyout(); Native.SetSuspendState(false, false, false); }),
                new(L.T("Neu starten", "Restart"), "", () => { CloseFlyout(); Run("shutdown.exe", "/r /t 0"); }),
                new(L.T("Herunterfahren", "Shut down"), "", () => { CloseFlyout(); Run("shutdown.exe", "/s /hybrid /t 0"); }),
            };
        }
    }

    // ---------------- Layout ----------------

    private void Arrange()
    {
        int pad = R(8), lw = R(270);
        _left = new Rectangle(pad, pad, lw, Height - 2 * pad);
        _right = new Rectangle(_left.Right + R(8), pad, Width - _left.Right - R(8) - pad, Height - 2 * pad);

        int x = _left.X + R(6), w = _left.Width - R(12), y = _left.Y + R(6);
        _winStart = new Rectangle(x, y, w, R(40));
        y += R(44) + R(10);
        int listH = 12 * R(40);
        _list = new Rectangle(x, y, w, listH);
        _visibleRows = listH / R(40);
        _rowRects.Clear();
        for (int i = 0; i < _visibleRows; i++) _rowRects.Add(new Rectangle(x, y + i * R(40), w, R(38)));
        y += listH + R(10);
        _allBtn = new Rectangle(x, y, w, R(36));
        y += R(36) + R(10);
        _search = new Rectangle(x, y, w, R(36));

        _sideRects.Clear();
        int sy = _right.Y + R(8);
        foreach (var e in _side)
        {
            if (e == null) { _sideRects.Add(new Rectangle(_right.X, sy + R(4), _right.Width, 1)); sy += R(10); continue; }
            _sideRects.Add(new Rectangle(_right.X, sy, _right.Width, R(36)));
            sy += R(38);
        }
        _powerBtn = new Rectangle(_right.X, _right.Bottom - R(42), _right.Width, R(36));
        _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _rows.Count - _visibleRows));
    }

    // ---------------- Zeichnen ----------------

    private Bitmap? IconFor(string launch)
    {
        if (launch.Length == 0) return null;
        if (!_icons.TryGetValue(launch, out var bmp))
        {
            bmp = WinShell.ShellIcon(launch, R(24) <= 24 ? 24 : 32);
            _icons[launch] = bmp;
        }
        return bmp;
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(160, 160, 165));
        var accent = Fx.AccentLight();
        Fx.FillRound(g, Color.FromArgb(14, 255, 255, 255), _left, R(6));

        // Windows-Startmenü
        DrawRowBg(g, _winStart, _hover == -10, false);
        {
            // Windows-Logo aus vier Feldern
            int q = R(8), gap = R(2), lx = _winStart.X + R(20) - q - gap / 2, ly = _winStart.Y + _winStart.Height / 2 - q - gap / 2;
            using var logo = new SolidBrush(accent);
            g.FillRectangle(logo, lx, ly, q, q);
            g.FillRectangle(logo, lx + q + gap, ly, q, q);
            g.FillRectangle(logo, lx, ly + q + gap, q, q);
            g.FillRectangle(logo, lx + q + gap, ly + q + gap, q, q);
        }
        Txt.Draw(g, L.T("Windows-Startmenü", "Windows Start menu"), _itemFont, white,
            new RectangleF(_winStart.X + R(44), _winStart.Y, _winStart.Width - R(48), _winStart.Height), Fx.LeftEllipsis);
        using (var pen = new Pen(Color.FromArgb(50, 255, 255, 255)))
        {
            g.DrawLine(pen, _list.X + R(4), _list.Y - R(6), _list.Right - R(4), _list.Y - R(6));
            g.DrawLine(pen, _list.X + R(4), _allBtn.Y - R(6), _list.Right - R(4), _allBtn.Y - R(6));
        }

        // Liste
        for (int i = 0; i < _rowRects.Count; i++)
        {
            int ri = _scroll + i;
            if (ri >= _rows.Count) break;
            var row = _rows[ri];
            var r = _rowRects[i];
            DrawRowBg(g, r, _hover == i, ri == _sel);
            var ic = new Rectangle(r.X + R(8), r.Y + (r.Height - R(24)) / 2, R(24), R(24));
            if (row.Glyph != null)
                Txt.Draw(g, row.Glyph, Glyph16, white, ic, Fx.Center);
            else if (IconFor(row.Launch) is { } bmp)
            {
                var old = g.InterpolationMode;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(bmp, ic);
                g.InterpolationMode = old;
            }
            Txt.Draw(g, row.Name, _itemFont, white, new RectangleF(r.X + R(44), r.Y, r.Width - R(52), r.Height), Fx.LeftEllipsis);
        }
        if (_dragging && _dropAt >= 0)
        {
            int idx = Math.Clamp(_dropAt - _scroll, 0, _rowRects.Count);
            int ly = idx < _rowRects.Count ? _rowRects[idx].Y - R(1) : _rowRects[^1].Bottom + R(1);
            using var pen = new Pen(accent, R(2));
            g.DrawLine(pen, _list.X + R(6), ly, _list.Right - R(6), ly);
        }
        if (_mode == Mode.Search && _rows.Count == 0)
            Txt.Draw(g, L.T("Keine Treffer", "No results"), TextFont, gray, _list, Fx.Center);

        // Bildlaufleiste
        if (_rows.Count > _visibleRows)
        {
            float frac = _visibleRows / (float)_rows.Count;
            float top = _scroll / (float)_rows.Count;
            var bar = new RectangleF(_list.Right - R(3), _list.Y + _list.Height * top, R(3), Math.Max(R(20), _list.Height * frac));
            Fx.FillRound(g, Color.FromArgb(90, 255, 255, 255), bar, R(1.5f));
        }

        // Alle Programme / Zurück
        DrawRowBg(g, _allBtn, _hover == -11, false);
        Txt.Draw(g, _mode == Mode.Pins ? "" : "", GlyphFont, white,
            new Rectangle(_allBtn.X + R(8), _allBtn.Y, R(24), _allBtn.Height), Fx.Center);
        Txt.Draw(g, _mode == Mode.Pins ? L.T("Alle Programme", "All programs") : L.T("Zurück", "Back"), _itemFont, white,
            new RectangleF(_allBtn.X + R(44), _allBtn.Y, _allBtn.Width - R(48), _allBtn.Height), Fx.LeftEllipsis);

        // Suche
        Fx.FillRound(g, Color.FromArgb(30, 0, 0, 0), _search, R(5));
        Fx.DrawRound(g, _query.Length > 0 ? accent : Color.FromArgb(70, 255, 255, 255), _search, R(5));
        var textRect = new RectangleF(_search.X + R(10), _search.Y, _search.Width - R(40), _search.Height);
        if (_query.Length == 0)
        {
            using var ph = new Font(TextFont, FontStyle.Italic);
            Txt.Draw(g, L.T("Programme und Einstellungen durchsuchen", "Search programs and settings"), ph, gray, textRect, Fx.LeftEllipsis);
        }
        else
        {
            Txt.Draw(g, _query, _itemFont, white, textRect, Fx.LeftEllipsis);
            // Schreibmarke
            var size = g.MeasureString(_query, _itemFont, (int)textRect.Width, StringFormat.GenericTypographic);
            float cx = Math.Min(textRect.Right, textRect.X + size.Width + R(2));
            using var pen = new Pen(Color.White);
            g.DrawLine(pen, cx, _search.Y + R(9), cx, _search.Bottom - R(9));
        }
        Txt.Draw(g, "", GlyphFont, white, new Rectangle(_search.Right - R(32), _search.Y, R(28), _search.Height), Fx.Center);

        // Rechte Spalte
        for (int i = 0; i < _side.Count; i++)
        {
            var e = _side[i];
            var r = _sideRects[i];
            if (e == null)
            {
                using var pen = new Pen(Color.FromArgb(50, 255, 255, 255));
                g.DrawLine(pen, r.X + R(6), r.Y, r.Right - R(6), r.Y);
                continue;
            }
            DrawRowBg(g, r, _hoverSide == i, false);
            int tx = r.X + R(12);
            if (e.Glyph != null)
            {
                Txt.Draw(g, e.Glyph, Glyph16, white, new Rectangle(r.X + R(8), r.Y, R(24), r.Height), Fx.Center);
                tx = r.X + R(40);
            }
            Txt.Draw(g, e.Text, _itemFont, white, new RectangleF(tx, r.Y, r.Right - tx - R(6), r.Height), Fx.LeftEllipsis);
        }
        if (!_power)
        {
            DrawRowBg(g, _powerBtn, _hoverSide == 1000, false);
            Fx.DrawRound(g, Color.FromArgb(50, 255, 255, 255), _powerBtn, R(5));
            Txt.Draw(g, "", GlyphFont, white, new Rectangle(_powerBtn.X + R(8), _powerBtn.Y, R(24), _powerBtn.Height), Fx.Center);
            Txt.Draw(g, L.T("Herunterfahren", "Shut down"), _itemFont, white,
                new RectangleF(_powerBtn.X + R(40), _powerBtn.Y, _powerBtn.Width - R(70), _powerBtn.Height), Fx.LeftEllipsis);
            Txt.Draw(g, "", GlyphFont, white, new Rectangle(_powerBtn.Right - R(28), _powerBtn.Y, R(20), _powerBtn.Height), Fx.Center);
        }
    }

    private void DrawRowBg(Graphics g, Rectangle r, bool hover, bool selected)
    {
        if (selected) Fx.FillRound(g, Color.FromArgb(40, 255, 255, 255), r, R(5));
        else if (hover) Fx.FillRound(g, Color.FromArgb(24, 255, 255, 255), r, R(5));
    }

    // ---------------- Bedienung ----------------

    private int RowAt(Point p)
    {
        for (int i = 0; i < _rowRects.Count; i++)
            if (_rowRects[i].Contains(p) && _scroll + i < _rows.Count) return i;
        return -1;
    }

    private int SideAt(Point p)
    {
        for (int i = 0; i < _sideRects.Count; i++)
            if (_side[i] != null && _sideRects[i].Contains(p)) return i;
        return !_power && _powerBtn.Contains(p) ? 1000 : -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pressRow >= 0 && _mode == Mode.Pins && !_dragging && Math.Abs(e.Y - _pressAt.Y) > R(6))
            _dragging = true;
        if (_dragging)
        {
            int rel = (e.Y - _list.Y + R(20)) / R(40);
            _dropAt = Math.Clamp(_scroll + rel, 0, _rows.Count);
            Invalidate();
            return;
        }
        int h = _winStart.Contains(e.Location) ? -10 : _allBtn.Contains(e.Location) ? -11 : RowAt(e.Location);
        int hs = SideAt(e.Location);
        if (h != _hover || hs != _hoverSide)
        {
            _hover = h;
            _hoverSide = hs;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = _hoverSide = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && _mode == Mode.Pins && RowAt(e.Location) is var i and >= 0)
        {
            _pressRow = _scroll + i;
            _pressAt = e.Location;
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_rows.Count <= _visibleRows) return;
        _scroll = Math.Clamp(_scroll + (e.Delta > 0 ? -3 : 3), 0, _rows.Count - _visibleRows);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging)
        {
            MovePin(_pressRow, _dropAt);
            _dragging = false;
            _pressRow = _dropAt = -1;
            Invalidate();
            return;
        }
        _pressRow = -1;

        if (e.Button == MouseButtons.Right)
        {
            if (RowAt(e.Location) is var ri and >= 0) ShowRowMenu(_rows[_scroll + ri], PointToScreen(e.Location));
            return;
        }
        if (e.Button != MouseButtons.Left) return;

        if (_winStart.Contains(e.Location))
        {
            CloseFlyout();
            WindowsStartRequested?.Invoke();
            return;
        }
        if (_allBtn.Contains(e.Location))
        {
            SetMode(_mode == Mode.Pins ? Mode.All : Mode.Pins);
            return;
        }
        if (RowAt(e.Location) is var i and >= 0)
        {
            Run(_rows[_scroll + i]);
            return;
        }
        int s = SideAt(e.Location);
        if (s == 1000)
        {
            _power = true;
            BuildSide();
            Arrange();
            Invalidate();
        }
        else if (s >= 0) _side[s]?.Run();
    }

    private void SetMode(Mode m)
    {
        _mode = m;
        _scroll = 0;
        _sel = -1;
        if (m != Mode.Search) _query = "";
        BuildRows();
        Invalidate();
    }

    private void Run(Row row)
    {
        if (row.Glyph == "") return; // „Wird geladen …“
        CloseFlyout();
        if (row.IsWindowsSearch)
            AppCatalog.Launch("search-ms:query=" + Uri.EscapeDataString(row.Launch));
        else
            AppCatalog.Launch(row.Launch);
    }

    private void ShowRowMenu(Row row, Point screen)
    {
        if (row.IsWindowsSearch || row.IsSetting || row.Launch.Length == 0) return;
        bool store = row.Launch.StartsWith(Pins.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase);
        var items = new List<MenuPopup.Item>
        {
            new() { Text = L.T("Öffnen", "Open"), Glyph = "", Bold = true, Click = () => Run(row) },
        };
        if (!store)
        {
            items.Add(new() { Text = L.T("Als Administrator ausführen", "Run as administrator"), Glyph = "",
                              Click = () => { CloseFlyout(); AppCatalog.Launch(row.Launch, admin: true); } });
            items.Add(new() { Text = L.T("Dateispeicherort öffnen", "Open file location"), Glyph = "",
                              Click = () => { CloseFlyout(); OpenLocation(row.Launch); } });
        }
        items.Add(MenuPopup.Item.Sep());
        items.Add(row.Pinned
            ? new() { Text = L.T("Vom Startmenü lösen", "Unpin from Start"), Glyph = "", Click = () => SetPinned(row, false) }
            : new() { Text = L.T("An Startmenü anheften", "Pin to Start"), Glyph = "", Click = () => SetPinned(row, true) });

        var screenBounds = Screen.FromPoint(screen).Bounds;
        _menu.ShowAt(items, screen, Bottom, Bounds with { Y = screenBounds.Top, Height = Bottom - screenBounds.Top }, S);
    }

    private static void OpenLocation(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch { }
    }

    private void SetPinned(Row row, bool pin)
    {
        var cfg = _cfg();
        cfg.StartPins ??= new();
        if (pin)
        {
            if (!cfg.StartPins.Any(p => p.Path.Equals(row.Launch, StringComparison.OrdinalIgnoreCase)))
                cfg.StartPins.Add(new PinEntry { Path = row.Launch, Name = row.Name });
        }
        else cfg.StartPins.RemoveAll(p => p.Path.Equals(row.Launch, StringComparison.OrdinalIgnoreCase));
        cfg.Save();
        BuildRows();
        Win.ForceActivate(Handle);
        Invalidate();
    }

    private void MovePin(int from, int to)
    {
        var pins = _cfg().StartPins;
        if (pins == null || from < 0 || from >= pins.Count || to < 0) return;
        var item = pins[from];
        pins.RemoveAt(from);
        if (to > from) to--;
        pins.Insert(Math.Clamp(to, 0, pins.Count), item);
        _cfg().Save();
        BuildRows();
    }

    // ---------------- Tastatur ----------------

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (char.IsControl(e.KeyChar)) return;
        _query += e.KeyChar;
        if (_mode != Mode.Search) { _mode = Mode.Search; _scroll = 0; }
        BuildRows();
        Invalidate();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Escape:
                if (_query.Length > 0) SetMode(Mode.Pins);
                else CloseFlyout();
                break;
            case Keys.Back:
                if (_query.Length > 0)
                {
                    _query = _query[..^1];
                    if (_query.Length == 0) SetMode(Mode.Pins);
                    else { BuildRows(); Invalidate(); }
                }
                break;
            case Keys.Enter:
                if (_sel >= 0 && _sel < _rows.Count) Run(_rows[_sel]);
                else if (_rows.Count > 0 && _mode == Mode.Search) Run(_rows[0]);
                break;
            case Keys.Down:
            case Keys.Up:
                if (_rows.Count == 0) break;
                _sel = Math.Clamp(_sel + (e.KeyCode == Keys.Down ? 1 : -1), 0, _rows.Count - 1);
                if (_sel < _scroll) _scroll = _sel;
                if (_sel >= _scroll + _visibleRows) _scroll = _sel - _visibleRows + 1;
                Invalidate();
                break;
            default:
                return;
        }
        e.Handled = true;
        e.SuppressKeyPress = true;
    }
}
