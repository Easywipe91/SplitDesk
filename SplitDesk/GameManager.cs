namespace SplitDesk;

/// <summary>
/// Hält Spiele randlos auf ihrer Hälfte, begrenzt die Maus und meldet,
/// ob gerade ein Spiel im Vordergrund ist.
/// </summary>
internal sealed class GameManager : IDisposable
{
    private readonly Func<Layout> _layout;
    private readonly Func<AppConfig> _cfg;
    private readonly HashSet<IntPtr> _marked = new();
    private readonly Dictionary<IntPtr, DateTime> _lastFix = new();
    private readonly Native.WinEventDelegate _fgDelegate;
    private readonly IntPtr _fgHook;
    private ITaskbarList2? _taskbarList;
    private bool _clipActive;
    private bool _gameForeground;
    public bool IsGameForeground => _gameForeground;

    /// <summary>Per Hotkey abschaltbar, falls die Maus mal raus muss.</summary>
    public bool ClipEnabled { get; set; } = true;

    /// <summary>Exe des Spiels im Vordergrund, sonst null.</summary>
    public string? CurrentGameExe { get; private set; }

    /// <summary>Zusätzlich "abdeckende" Fenster (z. B. Browser-Vollbild auf einer Hälfte).</summary>
    public Func<IntPtr, bool>? CoverCheck { get; set; }

    private IntPtr _coverHwnd;

    /// <summary>Spiel oder Vollbild-Fenster im Vordergrund (true) bzw. nicht mehr (false), mit Fenster.</summary>
    public event Action<bool, IntPtr>? GameForegroundChanged;
    public event Action<IntPtr>? ForegroundChanged;

    /// <summary>Prozess des Spiels im Vordergrund (0 = keins) – für den Spielmodus.</summary>
    public event Action<uint>? GamePidChanged;
    private uint _gamePid;

    public GameManager(Func<Layout> layout, Func<AppConfig> cfg)
    {
        _layout = layout;
        _cfg = cfg;
        _fgDelegate = OnForeground;
        _fgHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _fgDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
    }

    private void OnForeground(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
    {
        Perf.Count("Vordergrund gewechselt");
        Perf.Run("Vordergrundwechsel", () =>
        {
            ForegroundChanged?.Invoke(h);
            UpdateForeground();
        });
    }

    public bool IsGameWindow(IntPtr h)
    {
        // Billige Prüfungen zuerst – das läuft für jedes Fenster-Ereignis von Windows
        if (h == IntPtr.Zero) return false;
        var cfg = _cfg();
        if (cfg.Games.Count == 0) return false;
        if (!Native.IsWindowVisible(h)) return false;
        if (Native.GetAncestor(h, Native.GA_ROOT) != h) return false;
        if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return false;
        if ((Win.ExStyle(h) & Native.WS_EX_TOOLWINDOW) != 0) return false;
        if (!cfg.IsGame(Win.ExeName(h))) return false;
        var r = Win.Rect(h);
        return r.Width >= 320 && r.Height >= 240; // Splash-Screens/Launcher-Popups ignorieren
    }

    public void Tick()
    {
        if (_cfg().Games.Count == 0)
        {
            UpdateForeground(); // nur Vordergrund prüfen – ohne gespeicherte Spiele keine Fensterabfrage
            return;
        }
        var lay = _layout();
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsIconic(h) && IsGameWindow(h)) Enforce(h, lay);
            return true;
        }, IntPtr.Zero);

        foreach (var h in _lastFix.Keys.Where(k => !Native.IsWindow(k)).ToList()) _lastFix.Remove(h);
        foreach (var h in _fixTimes.Keys.Where(k => !Native.IsWindow(k)).ToList()) _fixTimes.Remove(h);
        foreach (var h in _backoffUntil.Keys.Where(k => !Native.IsWindow(k)).ToList()) _backoffUntil.Remove(h);
        _marked.RemoveWhere(h => !Native.IsWindow(h));

        UpdateForeground();
    }

    /// <summary>Vom Location-Hook: Spiel hat sich selbst verschoben/vergrößert.</summary>
    public void OnGameMoved(IntPtr h)
    {
        if (Native.IsIconic(h)) return;
        if (_lastFix.TryGetValue(h, out var t) && (DateTime.UtcNow - t).TotalMilliseconds < 150) return;
        Enforce(h, _layout());
    }

    /// <summary>Hälfte des Spiels – oder der ganze Monitor, wenn so eingestellt.</summary>
    private Rectangle ZoneFor(IntPtr h, Layout lay) =>
        _cfg().IsFullMonitorGame(Win.ExeName(h)) ? lay.Monitor : lay.GameZone;

    private void Enforce(IntPtr h, Layout lay)
    {
        var zone = ZoneFor(h, lay);

        long style = Win.Style(h);
        long ex = Win.ExStyle(h);
        long newStyle = style & ~(Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_SYSMENU
                                  | Native.WS_MINIMIZEBOX | Native.WS_MAXIMIZEBOX);
        long newEx = ex & ~(Native.WS_EX_DLGMODALFRAME | Native.WS_EX_CLIENTEDGE
                            | Native.WS_EX_STATICEDGE | Native.WS_EX_WINDOWEDGE);
        bool styleChanged = newStyle != style || newEx != ex;

        if (_marked.Add(h)) MarkFullscreen(h);

        // Wehrt sich das Spiel gegen die Hälfte (setzt sich immer wieder selbst zurück), nicht endlos
        // nachkorrigieren – jedes Verschieben/Umrahmen kann im Spiel einen Ruckler auslösen.
        if (_backoffUntil.TryGetValue(h, out var until) && DateTime.UtcNow < until) return;

        bool zoomed = Native.IsZoomed(h);
        var before = Win.Rect(h);
        if (!styleChanged && !zoomed && before == zone) return; // alles passt – nichts anfassen

        if (zoomed) Native.ShowWindow(h, Native.SW_RESTORE);

        if (styleChanged)
        {
            Native.SetWindowLongPtr(h, Native.GWL_STYLE, new IntPtr(newStyle));
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(newEx));
        }

        if (styleChanged || zoomed || Win.Rect(h) != zone)
        {
            uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS;
            if (styleChanged) flags |= Native.SWP_FRAMECHANGED; // Rahmen nur neu berechnen, wenn er sich geändert hat
            Native.SetWindowPos(h, IntPtr.Zero, zone.X, zone.Y, zone.Width, zone.Height, flags);
            _lastFix[h] = DateTime.UtcNow;
            NoteFix(h, before, zone, styleChanged, zoomed);
        }
    }

    private readonly Dictionary<IntPtr, List<DateTime>> _fixTimes = new();
    private readonly Dictionary<IntPtr, DateTime> _backoffUntil = new();

    /// <summary>Korrekturen mitzählen; zu viele in kurzer Zeit → Pause und im Log vermerken.</summary>
    private void NoteFix(IntPtr h, Rectangle before, Rectangle zone, bool style, bool zoomed)
    {
        var now = DateTime.UtcNow;
        if (!_fixTimes.TryGetValue(h, out var times)) _fixTimes[h] = times = new List<DateTime>();
        times.RemoveAll(t => (now - t).TotalSeconds > 15);
        times.Add(now);
        if (times.Count < 5) return;
        times.Clear();
        _backoffUntil[h] = now.AddSeconds(30);
        Log.Write($"Spiel {Win.ExeName(h)} setzt sich immer wieder zurück ({before} statt {zone}" +
                  $"{(style ? ", Rahmen" : "")}{(zoomed ? ", maximiert" : "")}) – 30 s Pause, um Ruckler zu vermeiden");
    }

    /// <summary>Sagt der Windows-Taskleiste, dass dieses Fenster "Vollbild" ist.</summary>
    public void MarkFullscreen(IntPtr h)
    {
        try
        {
            if (_taskbarList == null)
            {
                _taskbarList = (ITaskbarList2)new TaskbarListCom();
                _taskbarList.HrInit();
            }
            _taskbarList.MarkFullscreenWindow(h, true);
        }
        catch { /* nicht kritisch */ }
    }

    private void UpdateForeground()
    {
        var fg = Native.GetForegroundWindow();
        bool gameFg = IsGameWindow(fg);
        CurrentGameExe = gameFg ? Win.ExeName(fg) : null;

        // Spielmodus: SplitDesk hält sich zurück, solange ein Spiel vorne ist
        uint pid = gameFg ? Win.Pid(fg) : 0;
        if (pid != _gamePid)
        {
            _gamePid = pid;
            Perf.InGame = pid != 0;
            GamePidChanged?.Invoke(pid);
        }

        bool cover = gameFg || (fg != IntPtr.Zero && (CoverCheck?.Invoke(fg) ?? false));
        if (cover != _gameForeground || (cover && fg != _coverHwnd))
        {
            _gameForeground = cover;
            _coverHwnd = cover ? fg : IntPtr.Zero;
            GameForegroundChanged?.Invoke(cover, fg);
        }

        var zone = gameFg ? ZoneFor(fg, _layout()) : Rectangle.Empty;
        // Nur fangen, solange die Maus über dem Spiel ist. Hat man sie bewusst herausbewegt (Win-Taste,
        // Alt+Tab, Startmenü …), bleibt sie frei – auch wenn das Spiel kurz wieder vorne ist –, bis sie
        // wieder über das Spiel fährt. So lassen sich Taskleiste und andere Hälfte anklicken.
        if (gameFg && ClipEnabled && _cfg().ClipCursorInGames && zone.Contains(Cursor.Position)
            && Environment.TickCount64 >= Volatile.Read(ref _freeUntil))
        {
            // Nur setzen, wenn das Spiel nicht schon selbst enger begrenzt
            Native.GetClipCursor(out var current);
            var cur = current.ToRectangle();
            if (!zone.Contains(cur) || cur == _layout().Monitor || !_clipActive)
            {
                var r = Native.RECT.From(zone);
                Native.ClipCursor(ref r);
            }
            _clipActive = true;
        }
        else if (_clipActive)
        {
            Native.ClipCursorNone(IntPtr.Zero);
            _clipActive = false;
        }
    }

    /// <summary>Vordergrund sofort neu prüfen (eigene Fenster wie das Startmenü meldet der Windows-Hook nicht).</summary>
    public void RefreshForeground() => UpdateForeground();

    private const int FreeMs = 1500;
    private long _freeUntil;  // bis dahin die Maus nicht wieder einfangen
    private int _freeing;

    /// <summary>
    /// Win-Taste im Spiel: Maus sofort freigeben, statt auf den nächsten Takt oder das Spiel zu warten.
    /// Läuft im Tastatur-Thread – nur kurze, threadsichere Aufrufe.
    /// </summary>
    public void FreeCursorNow()
    {
        if (Volatile.Read(ref _gamePid) == 0) return; // kein Spiel vorne
        bool ours = _cfg().ClipCursorInGames;
        Volatile.Write(ref _freeUntil, Environment.TickCount64 + FreeMs);
        if (ours) Native.ClipCursorNone(IntPtr.Zero);
        if (Interlocked.Exchange(ref _freeing, 1) != 0) return;

        // Manche Spiele fangen die Maus gleich wieder ein, bis sie den Wechsel bemerkt haben – kurz nachfassen
        var game = Native.GetForegroundWindow();
        _ = Task.Run(async () =>
        {
            try
            {
                bool left = false; // Spiel ist nicht mehr vorne
                while (Environment.TickCount64 < Volatile.Read(ref _freeUntil))
                {
                    if (Native.GetForegroundWindow() != game) left = true;
                    else if (left) break; // zurück im Spiel – ab jetzt gehört ihm die Maus wieder
                    // Fängt nur das Spiel selbst die Maus, erst eingreifen, wenn es nicht mehr vorne ist
                    if (ours || left) Native.ClipCursorNone(IntPtr.Zero);
                    await Task.Delay(25);
                }
            }
            finally { Interlocked.Exchange(ref _freeing, 0); }
        });
    }

    public void ReleaseCursor()
    {
        Native.ClipCursorNone(IntPtr.Zero);
        _clipActive = false;
    }

    public void Dispose()
    {
        if (_fgHook != IntPtr.Zero) Native.UnhookWinEvent(_fgHook);
        ReleaseCursor();
    }
}
