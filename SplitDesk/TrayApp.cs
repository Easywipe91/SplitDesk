using System.Diagnostics;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Verdrahtet alles: Tray-Icon, Hotkeys, Taskleiste, Fenster- und Spielverwaltung.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private enum Hk { DockLeft = 1, DockRight, Toggle, Restore, ToggleGame, ToggleClip }

    private volatile AppConfig _cfg;   // volatile: wird auch vom Tastatur-Thread gelesen
    private volatile Layout _layout;
    private readonly SplitTaskbar _bar;   // linke Leiste (trägt auch die Hotkeys)
    private readonly SplitTaskbar _bar2;  // rechte Leiste
    private SplitTaskbar[] Bars => new[] { _bar, _bar2 };
    private readonly TaskbarHider _hider = new();
    private readonly TrayHost _trayHost = new();
    private readonly GameManager _games;
    private int _statsBusy;
    private readonly Blackout _blackout;
    private readonly SceneManager _scenes;
    private readonly SceneToast _toast = new();
    private readonly ScenePipe _pipe;
    private readonly DragWatch _dragWatch;
    private readonly ZoneManager _zones;
    private readonly NotifyIcon _tray;
    private readonly MouseBattery _battery;
    private SettingsForm? _settings;
    private readonly RegisteredWaitHandle? _showWait;
    private readonly EventWaitHandle _exitSignal = Program.CreateSignal(Program.ExitSignalName);
    private readonly RegisteredWaitHandle? _exitWait;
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
    private int _updatePercent = -1;
    private string _updateText = $"Version {Updater.Current.ToString(3)}";

    private readonly System.Windows.Forms.Timer _healthTimer = new() { Interval = 30_000 };
    private int _tickCount;

    public TrayApp(bool showSettings, EventWaitHandle? showSignal, bool updated = false,
        bool recovered = false, string? rolledBack = null)
    {
        _cfg = AppConfig.Load();
        _cfg.Backup(); // tägliche Sicherung

        _bar = new SplitTaskbar(() => _cfg, _trayHost);
        _bar2 = new SplitTaskbar(() => _cfg, _trayHost);
        _ = _bar.Handle; // Fenster erzeugen (für DPI und Hotkeys)
        _ = _bar2.Handle;
        _layout = ComputeLayout();
        Perf.StartWatch(_bar); // Hänger der Oberfläche erkennen und ins Log schreiben

        _games = new GameManager(() => _layout, () => _cfg);
        _zones = new ZoneManager(() => _layout, () => _cfg, _games);
        _games.GamePidChanged += pid => _zones.SetGameMode(pid); // Spielmodus: Fenster-Ereignisse drosseln

        // Spiel im Vordergrund: nur die Leiste auf der Spielhälfte geht hinter das Spiel
        // Spiel/Vollbild im Vordergrund: nur die Leiste auf dessen Hälfte geht dahinter
        _games.CoverCheck = h => _zones.IsHalfFullscreen(h);
        _blackout = new Blackout(() => _cfg, _zones.EmptyHalfBesideFullscreen);
        _scenes = new SceneManager(() => _cfg, () => _layout, _zones);
        _pipe = new ScenePipe((cmd, scene) => { try { _bar.BeginInvoke(new Action(() => SceneCommand(cmd, scene))); } catch { } });
        _scenes.Changed += PublishScenes;
        _scenes.Progress += (s, text, percent, done) =>
        {
            float scale = Native.GetDpiForWindow(_bar.Handle) / 96f;
            _toast.Report(L.T($"Szene „{s.Name}“", $"Scene \"{s.Name}\""), text, percent, done, _layout.WorkFor(Cursor.Position), scale);
        };
        PublishScenes();
        _dragWatch = new DragWatch(Bars.ToArray());
        _ = Task.Run(DeckPlugin.Refresh);
        _games.GameForegroundChanged += (cover, h) =>
        {
            _coverWindow = cover && !_zones.IsHalfFullscreen(h) ? h : IntPtr.Zero;
            UpdateBarCover();
        };
        _games.ForegroundChanged += h => { UpdateBarCover(); _zones.WatchInside(); };
        _zones.FullscreenChanged += UpdateBarCover;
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
            bar.SelfMenuRequested += pt => _tray?.ContextMenuStrip?.Show(pt, ToolStripDropDownDirection.AboveLeft);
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
        _battery = new MouseBattery(() => _cfg, ShowSettings);

        RegisterHotkeys();
        RegisterSceneHotkeys();
        _zones.DockExistingMaximized();
        _zones.ApplyRules(); // Programme mit fester Hälfte (auch nach einem Neustart)

        // Win+Pfeiltasten: nur abfangen, wenn ein passendes Fenster vorne ist.
        // Läuft im Tastatur-Thread (nur lesende, threadsichere Prüfungen) – die Arbeit macht der UI-Thread.
        _keys = new KeyboardHook
        {
            WinArrow = (key, shift) =>
            {
                if (!_zones.CanHandleWinArrow())
                {
                    Log.Write("Win+Pfeil an Windows weitergegeben: " + _zones.DescribeForeground());
                    return false;
                }
                try
                {
                    _bar.BeginInvoke(new Action(() =>
                    {
                        // "Maskentaste", damit Windows beim Loslassen von Win nicht das Startmenü öffnet
                        Win.Tap(0xE8);
                        _zones.HandleWinArrow(key, shift);
                    }));
                }
                catch { return false; }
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

        // Deinstallation (oder ein Skript) bittet um sauberes Beenden
        _exitWait = ThreadPool.RegisterWaitForSingleObject(_exitSignal,
            (_, _) => { try { _bar.BeginInvoke(new Action(ExitThread)); } catch { } },
            null, -1, true);

        // Lautstärke: Windows meldet Änderungen (aus einem eigenen Thread) → Symbole auf dem UI-Thread anpassen
        Audio.Changed += () =>
        {
            try { _bar.BeginInvoke(new Action(() => { foreach (var bar in Bars) bar.UpdateVolume(); })); } catch { }
        };
        foreach (var bar in Bars) bar.UpdateVolume();

        // Win-Taste allein → eigenes Startmenü auf der Hälfte mit der Maus.
        // Läuft im Tastatur-Thread: nur unveränderliche Daten lesen, die Arbeit macht der UI-Thread.
        _keys!.WinDown = _games.FreeCursorNow; // im Spiel gefangene Maus sofort freigeben
        _keys.WinAlone = () =>
        {
            var cfg = _cfg;
            var lay = _layout;
            if (!cfg.HideWindowsTaskbar || !cfg.OwnStartMenu) return false;
            bool hasLeft = !lay.TaskbarLeft.IsEmpty, hasRight = !lay.TaskbarRight.IsEmpty;
            if (!hasLeft && !hasRight) return false;
            Native.GetCursorPos(out var p);
            bool left = hasLeft && (!hasRight || p.X < lay.TaskbarRight.Left);
            try
            {
                _bar.BeginInvoke(new Action(() =>
                {
                    var bar = left ? _bar : _bar2;
                    foreach (var other in Bars) if (other != bar) other.CloseStart();
                    if (bar.Visible) bar.ToggleStart();
                    _games.RefreshForeground();
                    UpdateBarCover(); // Startmenü über einem Video: Leiste mit zeigen
                }));
            }
            catch { return false; }
            return true;
        };

        // Helligkeit per DDC/CI: einmal prüfen; kann der Monitor das, bekommt die Leiste ein Helligkeitssymbol
        Brightness.Changed += () =>
        {
            try { _bar.BeginInvoke(new Action(() => { foreach (var bar in Bars) bar.ApplySettings(); })); } catch { }
        };
        Brightness.RefreshAsync();

        Notes.CountChanged += () =>
        {
            try { _bar.BeginInvoke(new Action(() => { foreach (var bar in Bars) bar.NotesChanged(); })); } catch { }
        };

        if (showSettings) ShowSettings();

        if (updated) ShowWhatsNew();
        if (recovered)
            Balloon(L.T("SplitDesk neu gestartet", "SplitDesk restarted"), L.T("SplitDesk wurde nach einem Fehler automatisch neu gestartet.", "SplitDesk was restarted automatically after an error."));
        if (rolledBack != null)
            Balloon(L.T("Update zurückgenommen", "Update rolled back"),
                L.T($"Version {rolledBack} lief nicht stabil – zurück auf {Updater.Current.ToString(3)}. Sie wird übersprungen.", $"Version {rolledBack} was not stable – back to {Updater.Current.ToString(3)}. It will be skipped."));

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
            Balloon(L.T("SplitDesk aktualisiert", "SplitDesk updated"), L.T($"Jetzt auf Version {version}.", $"Now on version {version}."));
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

    /// <summary>percent: Fortschritt des Downloads (-1 = keiner) – Balken in den Einstellungen und am SplitDesk-Symbol.</summary>
    private void SetUpdateText(string text, bool busy = false, int percent = -1)
    {
        _updateText = text;
        _updatePercent = percent;
        _settings?.SetUpdateStatus(text, busy, percent);
        foreach (var bar in Bars) bar.SetUpdateProgress(percent);
    }

    private async Task CheckForUpdates(bool manual)
    {
        if (_updating) return;
        _updating = true;
        try
        {
            SetUpdateText(L.T("Suche nach Updates …", "Checking for updates …"), busy: true);
            var release = await Updater.CheckAsync();
            var current = Updater.Current;
            if (release == null)
            {
                SetUpdateText(L.T($"Version {current.ToString(3)} – Update-Prüfung fehlgeschlagen", $"Version {current.ToString(3)} – update check failed"));
                return;
            }
            if (release.Version <= current)
            {
                SetUpdateText(L.T($"Version {current.ToString(3)} – aktuell", $"Version {current.ToString(3)} – up to date"));
                return;
            }
            if (!manual && _cfg.SkippedVersion == release.Version.ToString(3))
            {
                SetUpdateText(L.T($"Version {current.ToString(3)} – {release.Version.ToString(3)} übersprungen (lief nicht stabil)", $"Version {current.ToString(3)} – {release.Version.ToString(3)} skipped (was not stable)"));
                return;
            }

            SetUpdateText(L.T($"Lade Version {release.Version.ToString(3)} …", $"Downloading version {release.Version.ToString(3)} …"), busy: true);
            var file = await Updater.DownloadAsync(release, percent =>
            {
                SetUpdateText(L.T($"Lade Version {release.Version.ToString(3)} … {percent} %", $"Downloading version {release.Version.ToString(3)} … {percent} %"), busy: true, percent);
            });
            if (file == null)
            {
                SetUpdateText(L.T($"Download von {release.Version.ToString(3)} fehlgeschlagen", $"Download of {release.Version.ToString(3)} failed"));
                return;
            }

            // Nicht mitten im Spiel neu starten – warten, bis kein Spiel/Vollbild mehr vorne ist
            while (_games.CurrentGameExe != null && !manual)
            {
                SetUpdateText(L.T($"Version {release.Version.ToString(3)} bereit – wird nach dem Spiel installiert", $"Version {release.Version.ToString(3)} ready – installs after the game"));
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

            SetUpdateText(L.T($"Installiere Version {release.Version.ToString(3)} …", $"Installing version {release.Version.ToString(3)} …"), busy: true);
            if (Updater.Install(file, release.Version))
            {
                Guardian.MarkClean();
                ExitThread(); // neue Version übernimmt
                return;
            }
            SetUpdateText(L.T("Installation fehlgeschlagen (Details im Log)", "Installation failed (details in log)"));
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
                // beschreiben den Zustand dieses PCs, nicht die gesicherten Einstellungen
                loaded.FastStart = _cfg.FastStart;
                loaded.WindowsSnapBefore = _cfg.WindowsSnapBefore;
                _cfg = loaded;
                _cfg.Save();
                ApplyNewLayout();
                _battery.Apply();
                foreach (var bar in Bars) bar.ReloadPinsNow();
                _zones.ApplyRules();
                PublishScenes();
                _settings?.LoadFromConfig();
                Balloon("SplitDesk", L.T("Einstellungen geladen", "Settings loaded"));
            };
            _settings.Scenes.SaveRequested += name => _scenes.Save(name);
            _settings.Scenes.UpdateRequested += _scenes.Capture;
            _settings.Scenes.ApplyRequested += scene => _ = _scenes.Apply(scene);
            _settings.Scenes.Changed += () =>
            {
                _cfg.Save();
                RegisterSceneHotkeys();
                _pipe.Publish(_scenes, _cfg.Scenes);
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
            _settings.SetUpdateStatus(_updateText, _updating, _updatePercent);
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
        _battery.Apply(); // vor den Leisten, sie richten die Breite danach
        foreach (var bar in Bars) bar.ApplySettings(); // z. B. neues Start-Symbol, Systemanzeige
        ApplyWindowsSnap();
        ApplyNewLayout();
        if (!_cfg.ClipCursorInGames) _games.ReleaseCursor();
        _games.Tick();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_settings is not { Visible: true }) return;
        var bar = _cfg.HideWindowsTaskbar ? L.T("eigene Taskleiste", "own taskbar") : L.T("Windows-Taskleiste", "Windows taskbar");
        var game = _games.CurrentGameExe is { } g ? L.T($"Spiel aktiv: {g}", $"game active: {g}") : L.T("kein Spiel im Vordergrund", "no game in foreground");
        _settings.SetStatus(L.T($"Läuft  →  {bar}, {game}", $"Running  →  {bar}, {game}"));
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
        if (!_cfg.HideWindowsTaskbar) TaskbarHider.RepairWorkArea();
        return Layout.Compute(_cfg, px);
    }

    private IntPtr _coverWindow;                 // Spiel im Vordergrund
    private readonly IntPtr[] _barBehind = new IntPtr[2]; // links/rechts: Leiste liegt hinter diesem Fenster

    /// <summary>
    /// Die Leiste einer Hälfte geht hinter ein Spiel oder Vollbild-Video dort. Beim Video bleibt sie auch dahinter,
    /// während man auf der anderen Hälfte arbeitet – sonst läge sie über dem unteren Bildrand.
    /// </summary>
    private void UpdateBarCover()
    {
        Set(0, _bar, _layout.TaskbarLeft, true);
        Set(1, _bar2, _layout.TaskbarRight, false);

        void Set(int i, SplitTaskbar bar, Rectangle area, bool left)
        {
            var behind = IntPtr.Zero;
            if (_coverWindow != IntPtr.Zero && Win.Rect(_coverWindow).IntersectsWith(area)) behind = _coverWindow;
            else if (_zones.FullscreenOn(left) is var f && f != IntPtr.Zero && Win.Rect(f).IntersectsWith(area)) behind = f;
            if (behind == _barBehind[i]) return;
            _barBehind[i] = behind;
            bar.SetGameMode(behind != IntPtr.Zero, behind);
        }
    }

    private void OnTick() => Perf.Run("Takt", TickCore);

    private void TickCore()
    {
        try
        {
            _tickCount++;
            Perf.Run("Windows-Taskleiste ausblenden", _hider.Enforce);
            if (!_cfg.HideWindowsTaskbar && _tickCount % 4 == 0) Perf.Run("Arbeitsbereich prüfen", CheckWorkArea);
            Perf.Run("Spiele prüfen", _games.Tick);

            _zones.WatchInside(); // Firefox-Vollbild
            UpdateBarCover();
            _blackout.Check(); // Vollbild auf einer Hälfte, andere leer → schwarz

            // Spielmodus: Spiel (oder Vollbild) vorne → alles, was nur der Anzeige dient, deutlich seltener
            bool game = _games.IsGameForeground;
            int slow = game ? 4 : 1;

            if (_cfg.HideWindowsTaskbar && _tickCount % (3 * slow) == 0) _ = Notes.RefreshCountAsync();
            if (_cfg.HideWindowsTaskbar && _tickCount % (30 * slow) == 0)
                Perf.Run("Netzlaufwerke", () => { foreach (var bar in Bars) bar.CheckDrives(); });
            if (_cfg.HideWindowsTaskbar && _cfg.ShowSysStats && _tickCount % 4 == 0)
            {
                // etwa alle 3 Sekunden (auch im Spiel), im Hintergrund
                if (Interlocked.Exchange(ref _statsBusy, 1) == 0)
                {
                    _ = Task.Run(() =>
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        try { SysStats.Sample(); }
                        catch (Exception ex) { Log.Write("Systemanzeige: " + ex.Message); }
                        finally { Interlocked.Exchange(ref _statsBusy, 0); }
                        Perf.Record("Systemanzeige messen (Hintergrund)", Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 250);
                        try { _bar.BeginInvoke(new Action(() => { foreach (var bar in Bars) bar.UpdateStats(); })); } catch { }
                    });
                }
            }
            foreach (var bar in Bars)
            {
                if (!bar.Visible) continue;
                // Fenster-Änderungen meldet Windows sofort (Shell-Hook) – hier nur als Absicherung
                if (_tickCount % (4 * slow) == 0) bar.RefreshWindows();
                bar.UpdateClock();
            }
            if (_tickCount % 4 == 0)
            {
                _zones.Prune();
                _zones.RestoreEdges();
                if (!game) _zones.AdoptPlaced();
                Badges.Prune();
                Win.PruneCache();
            }
            if (!game) SnapshotIfStable(); // im Spiel bewegt sich nichts – Standby-Fall erzwingt ihn ohnehin
            UpdateStatus();
        }
        catch (Exception ex)
        {
            Log.WriteLimited("tick", "Takt: " + ex);
        }
    }

    /// <summary>Windows-Taskleiste: Arbeitsbereich prüfen und bei Änderung die Hälften neu berechnen.</summary>
    private void CheckWorkArea()
    {
        TaskbarHider.RepairWorkArea();
        var work = TaskbarHider.CurrentWorkArea();
        if (Rectangle.Union(_layout.LeftWork, _layout.RightWork) != Rectangle.Intersect(work, _layout.Monitor))
        {
            Log.Write($"Arbeitsbereich geändert: {work}");
            ApplyNewLayout();
        }
    }

    private void ApplyNewLayout()
    {
        _layout = ComputeLayout();
        ApplyTaskbarMode();
        _zones.Relayout();
        _barBehind[0] = _barBehind[1] = new IntPtr(-1); // Leiste neu gesetzt: Reihenfolge neu bestimmen
        UpdateBarCover();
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
        _battery?.Apply(); // eigene Leiste zeichnet den Akku selbst, sonst Tray-Symbol
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        Brightness.ReconnectSoon();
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
                Brightness.ReconnectSoon();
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
            Balloon(L.T("Fehlerbericht erstellt", "Error report created"), Path.GetFileName(zip) + L.T(" liegt auf dem Desktop.", " is on the desktop."));
        }
        catch (Exception ex)
        {
            Log.Write("Fehlerbericht: " + ex.Message);
            MessageBox.Show(L.T("Fehlerbericht konnte nicht erstellt werden:\n", "Could not create error report:\n") + ex.Message, "SplitDesk",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ---------------- Hotkeys ----------------

    private void RegisterHotkeys()
    {
        const uint mods = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT;
        var keys = new (Hk id, Keys key, string name)[]
        {
            (Hk.DockLeft, Keys.Left, L.T("Strg+Alt+←", "Ctrl+Alt+←")),
            (Hk.DockRight, Keys.Right, L.T("Strg+Alt+→", "Ctrl+Alt+→")),
            (Hk.Toggle, Keys.Up, L.T("Strg+Alt+↑", "Ctrl+Alt+↑")),
            (Hk.Restore, Keys.Down, L.T("Strg+Alt+↓", "Ctrl+Alt+↓")),
            (Hk.ToggleGame, Keys.G, L.T("Strg+Alt+G", "Ctrl+Alt+G")),
            (Hk.ToggleClip, Keys.C, L.T("Strg+Alt+C", "Ctrl+Alt+C")),
        };

        var failed = new List<string>();
        foreach (var (id, key, name) in keys)
        {
            if (Native.RegisterHotKey(_bar.Handle, (int)id, mods, (uint)key)) _registeredHotkeys.Add((int)id);
            else failed.Add(name);
        }

        if (failed.Count > 0)
            Balloon(L.T("Hotkeys belegt", "Hotkeys in use"), L.T("Konnte nicht registrieren: ", "Could not register: ") + string.Join(", ", failed));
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

    // ---------------- Szenen ----------------

    private const int SceneHotkeyBase = 200;
    private string _sceneKeys = "";

    /// <summary>Strg+Alt+F1 … F9 für die Szenen belegen, die eins haben (nur bei Änderungen).</summary>
    private void RegisterSceneHotkeys()
    {
        var keys = _cfg.Scenes.Where(s => s.Hotkey is >= 1 and <= 9).Select(s => s.Hotkey).Distinct().Order().ToList();
        var signature = string.Join(",", keys);
        if (signature == _sceneKeys) return;
        _sceneKeys = signature;
        foreach (var id in _registeredHotkeys.Where(i => i > SceneHotkeyBase).ToList())
        {
            Native.UnregisterHotKey(_bar.Handle, id);
            _registeredHotkeys.Remove(id);
        }
        foreach (int n in keys)
        {
            if (Native.RegisterHotKey(_bar.Handle, SceneHotkeyBase + n, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, (uint)Keys.F1 + (uint)n - 1))
                _registeredHotkeys.Add(SceneHotkeyBase + n);
            else
                Balloon(L.T("Tastenkürzel belegt", "Shortcut in use"), SceneTab.HotkeyName(n) + L.T(" wird schon von einem anderen Programm benutzt.", " is already used by another program."));
        }
    }

    private void PublishScenes()
    {
        RegisterSceneHotkeys();
        _pipe.Publish(_scenes, _cfg.Scenes);
        if (_settings is { Visible: true } && _scenes.RunningId == null) _settings.Scenes.Reload();
    }

    /// <summary>Vom Stream Deck oder der Befehlszeile.</summary>
    private void SceneCommand(string cmd, string name)
    {
        if (_cleanedUp) return;
        if (cmd == "save" && name.Trim().Length > 0) _scenes.Save(name);
        else if (cmd == "apply")
        {
            if (_scenes.Find(name) is { } scene) _ = _scenes.Apply(scene);
            else Balloon("SplitDesk", L.T($"Szene „{name}“ gibt es nicht.", $"There is no scene \"{name}\"."));
        }
    }

    /// <summary>Menü am Tray-Symbol: Szene aufrufen oder die jetzige Anordnung speichern.</summary>
    private void FillSceneMenu(ToolStripMenuItem menu)
    {
        while (menu.DropDownItems.Count > 0) menu.DropDownItems[0].Dispose();
        foreach (var s in _cfg.Scenes)
        {
            var scene = s;
            menu.DropDownItems.Add(new ToolStripMenuItem(s.Name.Replace("&", "&&"), null, (_, _) => _ = _scenes.Apply(scene))
            {
                Checked = _scenes.ActiveId == s.Id,
                ShortcutKeyDisplayString = s.Hotkey > 0 ? SceneTab.HotkeyName(s.Hotkey) : null,
            });
        }
        if (_cfg.Scenes.Count > 0) menu.DropDownItems.Add(new ToolStripSeparator());
        menu.DropDownItems.Add(L.T("Jetzige Anordnung speichern …", "Save current arrangement …"), null, (_, _) => _bar.BeginInvoke(new Action(() =>
        {
            var name = SceneTab.Ask(null, L.T("Name der Szene (gleicher Name = überschreiben):", "Name of the scene (same name = overwrite):"), "");
            if (name == null) return;
            var scene = _scenes.Save(name);
            Balloon("SplitDesk", L.T($"Szene „{scene.Name}“ gespeichert ({scene.Windows.Count} Fenster).", $"Scene \"{scene.Name}\" saved ({scene.Windows.Count} windows)."));
        })));
    }

    private void OnHotkey(int id)
    {
        if (id is > SceneHotkeyBase and <= SceneHotkeyBase + 9)
        {
            if (_cfg.Scenes.FirstOrDefault(s => s.Hotkey == id - SceneHotkeyBase) is { } scene) _ = _scenes.Apply(scene);
            return;
        }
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
                Balloon(L.T("Maus", "Mouse"), _games.ClipEnabled ? L.T("Maus bleibt im Spiel", "Mouse stays in game") : L.T("Maus frei", "Mouse free"));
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
            Balloon(L.T("Spiel entfernt", "Game removed"), L.T($"{exe} wird nicht mehr verwaltet. Rahmen kommt nach Neustart des Spiels zurück.", $"{exe} is no longer managed. The border returns after restarting the game."));
        }
        else
        {
            _cfg.Games.Add(exe);
            Balloon(L.T("Spiel hinzugefügt", "Game added"), L.T($"{exe} läuft ab jetzt randlos auf der {(_cfg.GamesOnLeft ? "linken" : "rechten")} Hälfte.",
                $"{exe} now runs borderless on the {(_cfg.GamesOnLeft ? "left" : "right")} half."));
        }
        _cfg.Save();
        _games.Tick();
        _settings?.ReloadGames();
    }

    // ---------------- Tray-Menü ----------------

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var settings = new ToolStripMenuItem(L.T("Einstellungen …", "Settings …"), null, (_, _) => ShowSettings());
        settings.Font = new Font(settings.Font, FontStyle.Bold);
        menu.Items.Add(settings);
        var scenes = new ToolStripMenuItem(L.T("Szenen", "Scenes"));
        scenes.DropDownItems.Add("-"); // damit der Pfeil erscheint; gefüllt wird beim Öffnen
        menu.Items.Add(scenes);
        menu.Items.Add(L.T("Konfigurationsdatei öffnen", "Open config file"), null, (_, _) => OpenConfig());
        var bar = menu.Items.Add(L.T("Windows-Taskleiste kurz zeigen", "Show Windows taskbar briefly"), null, (_, _) => _hider.SetTemporarilyShown(true));
        menu.Items.Add(L.T("Fehlerbericht erstellen", "Create error report"), null, (_, _) => CreateReport());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(L.T("Beenden", "Exit"), null, (_, _) => ExitThread());
        menu.Opening += (_, _) =>
        {
            bar.Visible = _cfg.HideWindowsTaskbar;
            FillSceneMenu(scenes);
        };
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
        try { _exitWait?.Unregister(null); } catch { }
        try { _blackout?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        try { _dragWatch?.Dispose(); } catch { }
        try { _toast.Dispose(); } catch { }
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
        try { _battery?.Dispose(); } catch { }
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
