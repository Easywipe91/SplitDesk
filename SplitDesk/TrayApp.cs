using System.Diagnostics;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Verdrahtet alles: Tray-Icon, Hotkeys, Taskleiste, Fenster- und Spielverwaltung.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private enum Hk { DockLeft = 1, DockRight, Toggle, Restore, ToggleGame, ToggleClip }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private AppConfig _cfg;
    private Layout _layout;
    private readonly SplitTaskbar _bar;
    private readonly TaskbarHider _hider = new();
    private readonly GameManager _games;
    private readonly ZoneManager _zones;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly List<int> _registeredHotkeys = new();
    private bool _cleanedUp;

    public TrayApp()
    {
        _cfg = AppConfig.Load();

        _bar = new SplitTaskbar();
        _ = _bar.Handle; // Fenster erzeugen (für DPI und Hotkeys)
        _layout = ComputeLayout();

        _games = new GameManager(() => _layout, () => _cfg);
        _zones = new ZoneManager(() => _layout, () => _cfg, _games);

        _games.GameForegroundChanged += (isGame, h) => _bar.SetGameMode(isGame, h);
        _games.ForegroundChanged += h => _bar.SetLastForeground(h);
        _bar.HotkeyPressed += OnHotkey;
        _bar.TrayToggleRequested += () => _hider.SetTemporarilyShown(!_hider.TemporarilyShown);
        _bar.ExplorerRestarted += () => { if (_cfg.HideWindowsTaskbar) _hider.Activate(_layout.Monitor); };
        _bar.DockRequested += (h, left) => _zones.DockWindow(h, left);

        ApplyTaskbarMode();

        _autostartItem = new ToolStripMenuItem("Mit Windows starten") { Checked = IsAutostart() };
        _autostartItem.Click += (_, _) => ToggleAutostart();

        _tray = new NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "SplitDesk",
            Visible = true,
            ContextMenuStrip = BuildMenu(),
        };

        RegisterHotkeys();
        _zones.DockExistingMaximized();

        _timer = new System.Windows.Forms.Timer { Interval = 750 };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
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
            _hider.Enforce();
            _games.Tick();
            if (_bar.Visible)
            {
                _bar.RefreshWindows();
                _bar.UpdateClock();
            }
            _zones.Prune();
            Win.PruneCache();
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
            _bar.ApplyBounds(_layout.Taskbar);
            _bar.Show();
            _bar.RefreshWindows();
        }
        else
        {
            _hider.Restore();
            _bar.Hide(); // Fenster bleibt für Hotkeys erhalten
        }
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        if (_bar.InvokeRequired) _bar.BeginInvoke(new Action(ApplyNewLayout));
        else ApplyNewLayout();
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e) => Cleanup();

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

    private void OnHotkey(int id)
    {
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
    }

    // ---------------- Tray-Menü ----------------

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Konfiguration öffnen", null, (_, _) => OpenConfig());
        menu.Items.Add("Konfiguration neu laden", null, (_, _) =>
        {
            _cfg = AppConfig.Load();
            ApplyNewLayout();
            Balloon("SplitDesk", "Konfiguration neu geladen");
        });
        var ownBar = new ToolStripMenuItem("Eigene Taskleiste (Windows-Taskleiste ausblenden)") { Checked = _cfg.HideWindowsTaskbar };
        ownBar.Click += (_, _) =>
        {
            _cfg.HideWindowsTaskbar = !_cfg.HideWindowsTaskbar;
            ownBar.Checked = _cfg.HideWindowsTaskbar;
            _cfg.Save();
            ApplyNewLayout();
        };
        menu.Items.Add(ownBar);

        var clip = new ToolStripMenuItem("Maus im Spiel festhalten") { Checked = _cfg.ClipCursorInGames };
        clip.Click += (_, _) =>
        {
            _cfg.ClipCursorInGames = !_cfg.ClipCursorInGames;
            clip.Checked = _cfg.ClipCursorInGames;
            _cfg.Save();
            if (!_cfg.ClipCursorInGames) _games.ReleaseCursor();
        };
        menu.Items.Add(clip);
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Hotkeys anzeigen", null, (_, _) => MessageBox.Show(
            "Strg+Alt+←  Fenster auf linke Hälfte\n" +
            "Strg+Alt+→  Fenster auf rechte Hälfte\n" +
            "Strg+Alt+↑  Auf Hälfte maximieren / zurück\n" +
            "Strg+Alt+↓  Ursprüngliche Größe\n" +
            "Strg+Alt+G  Aktives Programm als Spiel an/aus\n" +
            "Strg+Alt+C  Maus im Spiel festhalten an/aus",
            "SplitDesk Hotkeys"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => ExitThread());
        return menu;
    }

    private static void OpenConfig()
    {
        try { Process.Start(new ProcessStartInfo(AppConfig.FilePath) { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppConfig.FilePath}\"")); }
    }

    private static bool IsAutostart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("SplitDesk") != null;
    }

    private void ToggleAutostart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key == null) return;
        if (IsAutostart()) key.DeleteValue("SplitDesk", false);
        else key.SetValue("SplitDesk", $"\"{Environment.ProcessPath}\"");
        _autostartItem.Checked = IsAutostart();
    }

    private void Balloon(string title, string text)
    {
        if (_tray == null) return;
        _tray.ShowBalloonTip(2500, title, text, ToolTipIcon.Info);
    }

    private static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            using var left = new SolidBrush(Color.FromArgb(76, 160, 255));
            using var right = new SolidBrush(Color.FromArgb(150, 150, 160));
            g.FillRectangle(left, 1, 7, 14, 18);
            g.FillRectangle(right, 17, 7, 14, 18);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    // ---------------- Aufräumen ----------------

    /// <summary>Taskleiste und Maus auf jeden Fall wiederherstellen.</summary>
    public void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        try { _timer?.Stop(); } catch { }
        try { _games?.Dispose(); } catch { }
        try { _zones?.Dispose(); } catch { }
        try { _hider.Restore(); } catch { }
        try
        {
            foreach (var id in _registeredHotkeys) Native.UnregisterHotKey(_bar.Handle, id);
        }
        catch { }
        try { if (_tray != null) _tray.Visible = false; } catch { }
    }

    protected override void ExitThreadCore()
    {
        Cleanup();
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        _bar.AllowClose = true;
        _bar.Close();
        _tray.Dispose();
        base.ExitThreadCore();
    }
}
