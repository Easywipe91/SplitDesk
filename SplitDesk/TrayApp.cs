using System.Diagnostics;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Verdrahtet alles: Tray-Icon, Hotkeys, Taskleiste, Fenster- und Spielverwaltung.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private enum Hk { DockLeft = 1, DockRight, Toggle, Restore, ToggleGame, ToggleClip }

    private AppConfig _cfg;
    private Layout _layout;
    private readonly SplitTaskbar _bar;   // linke Leiste (trägt auch die Hotkeys)
    private readonly SplitTaskbar _bar2;  // rechte Leiste
    private SplitTaskbar[] Bars => new[] { _bar, _bar2 };
    private readonly TaskbarHider _hider = new();
    private readonly TrayHost _trayHost = new();
    private readonly GameManager _games;
    private readonly ZoneManager _zones;
    private readonly NotifyIcon _tray;
    private SettingsForm? _settings;
    private readonly RegisteredWaitHandle? _showWait;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly List<int> _registeredHotkeys = new();
    private bool _cleanedUp;

    private readonly System.Windows.Forms.Timer _updateTimer = new();
    private KeyboardHook? _keys;

    // Layout merken/wiederherstellen (Standby, Monitor-Aus)
    private Rectangle _goodMonitor;
    private DateTime _mismatchSince = DateTime.MaxValue;
    private DateTime _noSnapshotUntil = DateTime.MinValue;
    private DateTime _lastSnapshot = DateTime.MinValue;
    private bool _updating;
    private string _updateText = $"Version {Updater.Current.ToString(3)}";

    private readonly System.Windows.Forms.Timer _healthTimer = new() { Interval = 30_000 };
    private int _tickCount;

    public TrayApp(bool showSettings, EventWaitHandle? showSignal, bool updated = false,
        bool recovered = false, string? rolledBack = null)
    {
        _cfg = AppConfig.Load();

        _bar = new SplitTaskbar(() => _cfg, _trayHost);
        _bar2 = new SplitTaskbar(() => _cfg, _trayHost);
        _ = _bar.Handle; // Fenster erzeugen (für DPI und Hotkeys)
        _ = _bar2.Handle;
        _layout = ComputeLayout();

        _games = new GameManager(() => _layout, () => _cfg);
        _zones = new ZoneManager(() => _layout, () => _cfg, _games);

        // Spiel im Vordergrund: nur die Leiste auf der Spielhälfte geht hinter das Spiel
        // Spiel/Vollbild im Vordergrund: nur die Leiste auf dessen Hälfte geht dahinter
        _games.CoverCheck = h => _zones.IsHalfFullscreen(h);
        _games.GameForegroundChanged += (cover, h) =>
        {
            var wr = cover && h != IntPtr.Zero ? Win.Rect(h) : Rectangle.Empty;
            _bar.SetGameMode(cover && wr.IntersectsWith(_layout.TaskbarLeft), h);
            _bar2.SetGameMode(cover && wr.IntersectsWith(_layout.TaskbarRight), h);
        };
        _bar.HotkeyPressed += OnHotkey;
        foreach (var bar in Bars)
        {
            var self = bar;
            _games.ForegroundChanged += h => self.SetLastForeground(h);
            bar.TrayToggleRequested += () => _hider.SetTemporarilyShown(!_hider.TemporarilyShown);
            bar.ExplorerRestarted += () => { if (_cfg.HideWindowsTaskbar) _hider.Activate(_layout.Monitor); };
            bar.DockRequested += (h, left) => _zones.DockWindow(h, left);
            bar.PinsChanged += () =>
            {
                _cfg.Save();
                foreach (var other in Bars) if (other != self) other.ReloadPinsNow();
            };
            bar.SettingsRequested += ShowSettings;
            bar.UseWindowsTaskbarRequested += () =>
            {
                _cfg.HideWindowsTaskbar = false;
                _cfg.Save();
                ApplyNewLayout();
                _settings?.LoadFromConfig();
            };
        }

        ApplyTaskbarMode();

        Autostart.Repair();

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Get(SystemInformation.SmallIconSize.Width),
            Text = "SplitDesk",
            Visible = true,
            ContextMenuStrip = BuildMenu(),
        };
        _tray.DoubleClick += (_, _) => ShowSettings();

        RegisterHotkeys();
        _zones.DockExistingMaximized();
        _zones.ApplyRules(); // Programme mit fester Hälfte (auch nach einem Neustart)

        // Win+Pfeiltasten: nur abfangen, wenn ein passendes Fenster vorne ist
        _keys = new KeyboardHook
        {
            WinArrow = (key, shift) =>
            {
                if (!_zones.CanHandleWinArrow())
                {
                    Log.Write("Win+Pfeil an Windows weitergegeben: " + _zones.DescribeForeground());
                    return false;
                }
                _bar.BeginInvoke(new Action(() =>
                {
                    // "Maskentaste", damit Windows beim Loslassen von Win nicht das Startmenü öffnet
                    Win.Tap(0xE8);
                    _zones.HandleWinArrow(key, shift);
                }));
                return true;
            },
        };

        _goodMonitor = Screen.PrimaryScreen!.Bounds;
        ApplyWindowsSnap();

        _timer = new System.Windows.Forms.Timer { Interval = 750 };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // Zweiter Programmstart öffnet die Einstellungen dieser Instanz
        if (showSignal != null)
            _showWait = ThreadPool.RegisterWaitForSingleObject(showSignal,
                (_, _) => { try { _bar.BeginInvoke(new Action(ShowSettings)); } catch { } },
                null, -1, false);

        if (showSettings) ShowSettings();

        if (updated) ShowWhatsNew();
        if (recovered)
            Balloon("SplitDesk neu gestartet", "SplitDesk wurde nach einem Fehler automatisch neu gestartet.");
        if (rolledBack != null)
            Balloon("Update zurückgenommen",
                $"Version {rolledBack} lief nicht stabil – zurück auf {Updater.Current.ToString(3)}. Sie wird übersprungen.");

        // Nach 30 s ohne Probleme: Update bestätigen, alte Datei aufräumen
        _healthTimer.Tick += (_, _) =>
        {
            _healthTimer.Stop();
            Updater.ConfirmHealthy();
        };
        _healthTimer.Start();

        // Updates: 20 s nach dem Start, danach alle 6 Stunden
        _updateTimer.Interval = 20_000;
        _updateTimer.Tick += (_, _) =>
        {
            _updateTimer.Interval = 6 * 60 * 60 * 1000;
            if (_cfg.AutoUpdate) _ = CheckForUpdates(manual: false);
        };
        _updateTimer.Start();
    }

    // ---------------- Updates ----------------

    /// <summary>Nach einem Update: Änderungen anzeigen (oder zumindest kurz melden).</summary>
    private void ShowWhatsNew()
    {
        var version = Updater.Current.ToString(3);
        string? notes = null;
        try
        {
            if (File.Exists(Updater.WhatsNewFile))
            {
                notes = File.ReadAllText(Updater.WhatsNewFile).Trim();
                File.Delete(Updater.WhatsNewFile);
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(notes))
        {
            Balloon("SplitDesk aktualisiert", $"Jetzt auf Version {version}.");
            return;
        }

        var form = new WhatsNewForm(version, notes);
        var zone = _layout.WorkFor(Cursor.Position);
        form.Location = new Point(
            zone.Left + Math.Max(0, (zone.Width - form.Width) / 2),
            zone.Top + Math.Max(0, (zone.Height - form.Height) / 2));
        form.FormClosed += (_, _) => form.Dispose();
        form.Show();
    }

    private void SetUpdateText(string text, bool busy = false)
    {
        _updateText = text;
        _settings?.SetUpdateStatus(text, busy);
    }

    private async Task CheckForUpdates(bool manual)
    {
        if (_updating) return;
        _updating = true;
        try
        {
            SetUpdateText("Suche nach Updates …", busy: true);
            var release = await Updater.CheckAsync();
            var current = Updater.Current;
            if (release == null)
            {
                SetUpdateText($"Version {current.ToString(3)} – Update-Prüfung fehlgeschlagen");
                return;
            }
            if (release.Version <= current)
            {
                SetUpdateText($"Version {current.ToString(3)} – aktuell");
                return;
            }
            if (!manual && _cfg.SkippedVersion == release.Version.ToString(3))
            {
                SetUpdateText($"Version {current.ToString(3)} – {release.Version.ToString(3)} übersprungen (lief nicht stabil)");
                return;
            }

            SetUpdateText($"Lade Version {release.Version.ToString(3)} …", busy: true);
            var file = await Updater.DownloadAsync(release);
            if (file == null)
            {
                SetUpdateText($"Download von {release.Version.ToString(3)} fehlgeschlagen");
                return;
            }

            // Nicht mitten im Spiel neu starten – warten, bis kein Spiel/Vollbild mehr vorne ist
            while (_games.CurrentGameExe != null && !manual)
            {
                SetUpdateText($"Version {release.Version.ToString(3)} bereit – wird nach dem Spiel installiert");
                await Task.Delay(30_000);
            }

            // Änderungen für "Was ist neu" nach dem Neustart bereitlegen
            var notes = await Updater.NotesBetweenAsync(current, release.Version) ?? release.Notes;
            try
            {
                Directory.CreateDirectory(AppConfig.Dir);
                File.WriteAllText(Updater.WhatsNewFile, notes);
            }
            catch { /* nicht kritisch */ }

            SetUpdateText($"Installiere Version {release.Version.ToString(3)} …", busy: true);
            if (Updater.Install(file, release.Version))
            {
                Guardian.MarkClean();
                ExitThread(); // neue Version übernimmt
                return;
            }
            SetUpdateText("Installation fehlgeschlagen (Details im Log)");
        }
        finally
        {
            _updating = false;
        }
    }

    // ---------------- Einstellungsfenster ----------------

    private void ShowSettings()
    {
        if (_settings == null)
        {
            _settings = new SettingsForm(() => _cfg, RunningExes);
            _settings.SettingsChanged += OnSettingsChanged;
            _settings.UpdateCheckRequested += () => _ = CheckForUpdates(manual: true);
            _settings.ReportRequested += CreateReport;
            _settings.ImportRequested += loaded =>
            {
                _cfg = loaded;
                _cfg.Save();
                ApplyNewLayout();
                foreach (var bar in Bars) bar.ReloadPinsNow();
                _zones.ApplyRules();
                _settings?.LoadFromConfig();
                Balloon("SplitDesk", "Einstellungen geladen");
            };
            _settings.RuleChanged += exe =>
            {
                _cfg.Save();
                _zones.ApplyRules(exe); // sofort auf offene Fenster anwenden
            };
        }

        if (!_settings.Visible)
        {
            _settings.LoadFromConfig();
            _settings.SetUpdateStatus(_updateText, _updating);
            UpdateStatus();
            _settings.Show();
            // Mittig auf der Hälfte, auf der die Maus gerade ist
            var zone = _layout.WorkFor(Cursor.Position);
            _settings.Location = new Point(
                zone.Left + Math.Max(0, (zone.Width - _settings.Width) / 2),
                zone.Top + Math.Max(0, (zone.Height - _settings.Height) / 2));
        }

        if (_settings.WindowState == FormWindowState.Minimized) _settings.WindowState = FormWindowState.Normal;
        _settings.Activate();
    }

    /// <summary>
    /// Solange SplitDesk das Ziehen übernimmt, ist Windows' eigenes Andocken aus – sonst rasten
    /// beide gleichzeitig ein. Der vorherige Zustand wird gemerkt und wiederhergestellt.
    /// </summary>
    private void ApplyWindowsSnap()
    {
        try
        {
            if (_cfg.DragDock)
            {
                if (_cfg.WindowsSnapBefore == null)
                {
                    _cfg.WindowsSnapBefore = Fx.WindowsSnapEnabled;
                    _cfg.Save();
                }
                if (Fx.WindowsSnapEnabled) Fx.WindowsSnapEnabled = false;
            }
            else
            {
                RestoreWindowsSnap();
            }
        }
        catch (Exception ex)
        {
            Log.Write("Windows-Andocken: " + ex.Message);
        }
    }

    private void RestoreWindowsSnap()
    {
        if (_cfg.WindowsSnapBefore is { } before)
        {
            Fx.WindowsSnapEnabled = before;
            _cfg.WindowsSnapBefore = null;
            _cfg.Save();
        }
    }

    private void OnSettingsChanged()
    {
        _cfg.Save();
        ApplyWindowsSnap();
        ApplyNewLayout();
        if (!_cfg.ClipCursorInGames) _games.ReleaseCursor();
        _games.Tick();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_settings is not { Visible: true }) return;
        var bar = _cfg.HideWindowsTaskbar ? "eigene Taskleiste" : "Windows-Taskleiste";
        var game = _games.CurrentGameExe is { } g ? $"Spiel aktiv: {g}" : "kein Spiel im Vordergrund";
        _settings.SetStatus($"Läuft  →  {bar}, {game}");
    }

    /// <summary>Exe-Namen aller offenen Programmfenster (für "Laufendes Programm").</summary>
    private static IEnumerable<string> RunningExes()
    {
        var set = new HashSet<string>();
        Native.EnumWindows((h, _) =>
        {
            if (Win.IsAppWindow(h))
            {
                var exe = Win.ExeName(h);
                if (exe.Length > 0 && exe != "explorer.exe" && exe != "applicationframehost.exe") set.Add(exe);
            }
            return true;
        }, IntPtr.Zero);
        return set;
    }

    private Layout ComputeLayout()
    {
        uint dpi = Native.GetDpiForWindow(_bar.Handle);
        if (dpi == 0) dpi = 96;
        int px = (int)Math.Round(_cfg.TaskbarHeight * dpi / 96.0);
        return Layout.Compute(_cfg, px);
    }

    private void OnTick()
    {
        try
        {
            _tickCount++;
            _hider.Enforce();
            _games.Tick();
            foreach (var bar in Bars)
            {
                if (!bar.Visible) continue;
                // Fenster-Änderungen meldet Windows sofort (Shell-Hook) – hier nur alle ~3 s als Absicherung
                if (_tickCount % 4 == 0) bar.RefreshWindows();
                bar.UpdateClock();
            }
            _zones.Prune();
            SnapshotIfStable();
            Win.PruneCache();
            UpdateStatus();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private void ApplyNewLayout()
    {
        _layout = ComputeLayout();
        ApplyTaskbarMode();
        _zones.Relayout();
    }

    /// <summary>Eigene Leiste + Windows-Leiste ausblenden, oder nur Original-Taskleiste.</summary>
    private void ApplyTaskbarMode()
    {
        if (_cfg.HideWindowsTaskbar)
        {
            _hider.Activate(_layout.Monitor);
            foreach (var (bar, rect) in new[] { (_bar, _layout.TaskbarLeft), (_bar2, _layout.TaskbarRight) })
            {
                if (rect.IsEmpty)
                {
                    bar.HidePopups();
                    bar.Hide();
                    continue;
                }
                bar.ApplyStyle();
                bar.ApplyBounds(rect);
                bar.Show();
            }
            _trayHost.Start();   // Tray-Symbole in die eigene Leiste holen
            SetWinNumberKeys(true);
            foreach (var bar in Bars)
            {
                if (!bar.Visible) continue;
                bar.RefreshWindows();
                bar.UpdateClock();
            }
        }
        else
        {
            _trayHost.Stop();    // Tray-Symbole gehen zurück an Windows
            SetWinNumberKeys(false);
            foreach (var bar in Bars)
            {
                bar.HidePopups();
                bar.Hide(); // Fenster bleibt für Hotkeys erhalten
            }
            _hider.Restore();
        }
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        _bar.BeginInvoke(new Action(() =>
        {
            _noSnapshotUntil = DateTime.UtcNow.AddSeconds(10);
            ApplyNewLayout();
            _ = RestoreLayoutSoon(2000, 3000);
        }));
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        _bar.BeginInvoke(new Action(() =>
        {
            if (e.Mode == PowerModes.Suspend)
            {
                SnapshotIfStable(force: true);
                _noSnapshotUntil = DateTime.MaxValue; // bis zum Aufwachen nichts mehr überschreiben
            }
            else if (e.Mode == PowerModes.Resume)
            {
                _noSnapshotUntil = DateTime.UtcNow.AddSeconds(15);
                _ = RestoreLayoutSoon(3000, 4000);
            }
        }));
    }

    // ---------------- Layout merken / wiederherstellen ----------------

    /// <summary>
    /// Alle paar Sekunden die Fensterpositionen merken – aber nur, wenn der Monitor in seiner
    /// normalen Auflösung läuft (sonst würden wir das "verrutschte" Layout speichern).
    /// </summary>
    private void SnapshotIfStable(bool force = false)
    {
        if (!_cfg.RestoreLayout) return;
        var now = DateTime.UtcNow;
        var bounds = Screen.PrimaryScreen!.Bounds;

        if (bounds != _goodMonitor)
        {
            // Dauerhaft andere Auflösung (z. B. bewusst umgestellt) → nach 60 s übernehmen
            if (_mismatchSince == DateTime.MaxValue) _mismatchSince = now;
            if ((now - _mismatchSince).TotalSeconds < 60) return;
            _goodMonitor = bounds;
        }
        _mismatchSince = DateTime.MaxValue;

        if (!force && (now < _noSnapshotUntil || (now - _lastSnapshot).TotalSeconds < 4)) return;
        _zones.TakeSnapshot();
        _lastSnapshot = now;
    }

    private async Task RestoreLayoutSoon(params int[] delays)
    {
        if (!_cfg.RestoreLayout) return;
        foreach (var d in delays)
        {
            await Task.Delay(d);
            if (_cleanedUp) return;
            if (Screen.PrimaryScreen!.Bounds != _goodMonitor) continue; // Monitor noch nicht zurück
            int moved = _zones.RestoreSnapshot();
            _zones.Relayout();
            if (moved > 0) Log.Write($"Layout wiederhergestellt: {moved} Fenster");
        }
        _noSnapshotUntil = DateTime.UtcNow.AddSeconds(3);
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        Guardian.MarkClean();
        Cleanup();
    }

    private void CreateReport()
    {
        try
        {
            var zip = Diagnostics.CreateReport(_layout);
            Diagnostics.ShowInExplorer(zip);
            Balloon("Fehlerbericht erstellt", Path.GetFileName(zip) + " liegt auf dem Desktop.");
        }
        catch (Exception ex)
        {
            Log.Write("Fehlerbericht: " + ex.Message);
            MessageBox.Show("Fehlerbericht konnte nicht erstellt werden:\n" + ex.Message, "SplitDesk",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ---------------- Hotkeys ----------------

    private void RegisterHotkeys()
    {
        const uint mods = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT;
        var keys = new (Hk id, Keys key, string name)[]
        {
            (Hk.DockLeft, Keys.Left, "Strg+Alt+←"),
            (Hk.DockRight, Keys.Right, "Strg+Alt+→"),
            (Hk.Toggle, Keys.Up, "Strg+Alt+↑"),
            (Hk.Restore, Keys.Down, "Strg+Alt+↓"),
            (Hk.ToggleGame, Keys.G, "Strg+Alt+G"),
            (Hk.ToggleClip, Keys.C, "Strg+Alt+C"),
        };

        var failed = new List<string>();
        foreach (var (id, key, name) in keys)
        {
            if (Native.RegisterHotKey(_bar.Handle, (int)id, mods, (uint)key)) _registeredHotkeys.Add((int)id);
            else failed.Add(name);
        }

        if (failed.Count > 0)
            Balloon("Hotkeys belegt", "Konnte nicht registrieren: " + string.Join(", ", failed));
    }

    private readonly HashSet<int> _winNumberKeys = new();

    /// <summary>Win+1 … Win+9 nur übernehmen, solange die eigene Leiste aktiv ist.</summary>
    private void SetWinNumberKeys(bool on)
    {
        for (int n = 1; n <= 9; n++)
        {
            int id = 100 + n;
            if (on && !_winNumberKeys.Contains(id))
            {
                if (Native.RegisterHotKey(_bar.Handle, id, 0x8 /* MOD_WIN */ | Native.MOD_NOREPEAT, (uint)('0' + n)))
                    _winNumberKeys.Add(id);
            }
            else if (!on && _winNumberKeys.Remove(id))
            {
                Native.UnregisterHotKey(_bar.Handle, id);
            }
        }
    }

    private void OnHotkey(int id)
    {
        if (id is > 100 and <= 109)
        {
            if (!_cfg.HideWindowsTaskbar) return;
            var bar = Bars.FirstOrDefault(b => b.Visible && b.Bounds.Contains(Cursor.Position.X, b.Bounds.Y))
                      ?? Bars.FirstOrDefault(b => b.Visible);
            bar?.ActivateIndex(id - 101);
            return;
        }
        switch ((Hk)id)
        {
            case Hk.DockLeft: _zones.DockForeground(true); break;
            case Hk.DockRight: _zones.DockForeground(false); break;
            case Hk.Toggle: _zones.ToggleForeground(); break;
            case Hk.Restore: _zones.RestoreForeground(); break;
            case Hk.ToggleGame: ToggleForegroundGame(); break;
            case Hk.ToggleClip:
                _games.ClipEnabled = !_games.ClipEnabled;
                if (!_games.ClipEnabled) _games.ReleaseCursor();
                Balloon("Maus", _games.ClipEnabled ? "Maus bleibt im Spiel" : "Maus frei");
                break;
        }
    }

    private void ToggleForegroundGame()
    {
        var fg = Native.GetAncestor(Native.GetForegroundWindow(), Native.GA_ROOT);
        if (fg == IntPtr.Zero || Win.IsOwnProcess(fg) || Win.IsShellWindow(fg)) return;
        var exe = Win.ExeName(fg);
        if (exe.Length == 0) return;

        if (_cfg.IsGame(exe))
        {
            _cfg.Games.RemoveAll(g => AppConfig.Normalize(g) == AppConfig.Normalize(exe));
            _cfg.FullMonitorGames.RemoveAll(g => AppConfig.Normalize(g) == AppConfig.Normalize(exe));
            _games.ReleaseCursor();
            Balloon("Spiel entfernt", $"{exe} wird nicht mehr verwaltet. Rahmen kommt nach Neustart des Spiels zurück.");
        }
        else
        {
            _cfg.Games.Add(exe);
            Balloon("Spiel hinzugefügt", $"{exe} läuft ab jetzt randlos auf der {(_cfg.GamesOnLeft ? "linken" : "rechten")} Hälfte.");
        }
        _cfg.Save();
        _games.Tick();
        _settings?.ReloadGames();
    }

    // ---------------- Tray-Menü ----------------

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var settings = new ToolStripMenuItem("Einstellungen …", null, (_, _) => ShowSettings());
        settings.Font = new Font(settings.Font, FontStyle.Bold);
        menu.Items.Add(settings);
        menu.Items.Add("Konfigurationsdatei öffnen", null, (_, _) => OpenConfig());
        menu.Items.Add("Windows-Taskleiste kurz zeigen", null, (_, _) => _hider.SetTemporarilyShown(true));
        menu.Items.Add("Fehlerbericht erstellen", null, (_, _) => CreateReport());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => menu.Items[2].Visible = _cfg.HideWindowsTaskbar;
        return menu;
    }

    private static void OpenConfig()
    {
        try { Process.Start(new ProcessStartInfo(AppConfig.FilePath) { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppConfig.FilePath}\"")); }
    }

    private void Balloon(string title, string text)
    {
        if (_tray == null) return;
        _tray.ShowBalloonTip(2500, title, text, ToolTipIcon.Info);
    }

    // ---------------- Aufräumen ----------------

    /// <summary>Taskleiste und Maus auf jeden Fall wiederherstellen.</summary>
    public void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        try { _timer?.Stop(); } catch { }
        try { _updateTimer.Stop(); } catch { }
        try { _healthTimer.Stop(); } catch { }
        try { _showWait?.Unregister(null); } catch { }
        try { _games?.Dispose(); } catch { }
        try { _keys?.Dispose(); } catch { }
        try { _zones?.Dispose(); } catch { }
        try { RestoreWindowsSnap(); } catch { }
        try { _trayHost.Stop(); } catch { }
        try { _hider.Restore(); } catch { }
        try
        {
            foreach (var id in _registeredHotkeys) Native.UnregisterHotKey(_bar.Handle, id);
            SetWinNumberKeys(false);
        }
        catch { }
        try { if (_tray != null) _tray.Visible = false; } catch { }
    }

    protected override void ExitThreadCore()
    {
        Guardian.MarkClean(); // gewolltes Beenden – der Wächter greift nicht ein
        Cleanup();
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_settings != null)
        {
            _settings.AllowClose = true;
            _settings.Close();
        }
        foreach (var bar in Bars)
        {
            bar.AllowClose = true;
            bar.Close();
        }
        _tray.Dispose();
        base.ExitThreadCore();
    }
}
