namespace SplitDesk;

/// <summary>
/// Sorgt dafür, dass "Maximieren" nur die eigene Hälfte füllt, und verschiebt Fenster per Hotkey.
/// Windows sieht weiterhin nur einen Monitor, daher wird ein maximiertes Fenster abgefangen,
/// wiederhergestellt und passgenau auf die Hälfte gelegt.
/// </summary>
internal sealed class ZoneManager : IDisposable
{
    private const int Tolerance = 16;

    private readonly Func<Layout> _layout;
    private readonly Func<AppConfig> _cfg;
    private readonly GameManager _games;
    private readonly Native.WinEventDelegate _locDelegate;
    private readonly Native.WinEventDelegate _moveDelegate;
    private readonly Native.WinEventDelegate _showDelegate;
    private IntPtr _hook;      // Fensterbewegungen aller Programme (im Spielmodus aus)
    private IntPtr _gameHook;  // im Spielmodus: nur Bewegungen des Spiels
    private readonly IntPtr _moveHook;
    private readonly IntPtr _showHook;

    private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    private const uint EVENT_OBJECT_SHOW = 0x8002;

    // Ziehen zum Andocken
    private readonly System.Windows.Forms.Timer _dragTimer = new() { Interval = 30 };
    private readonly SnapPreview _preview = new();
    private readonly SnapPicker _picker = new();
    private readonly SnapAssist _assist = new();
    private IntPtr _dragWin;
    private Rectangle? _dragTarget;
    private DateTime? _onSplitSince;

    // Platz (Hälfte + ganze/linke/rechte Spalte) je angedocktem Fenster
    private readonly Dictionary<IntPtr, (bool left, SlotKind kind)> _slotOf = new();

    private static float Scale => Math.Max(1f, Native.GetDpiForSystem() / 96f);
    private readonly Dictionary<IntPtr, (Rectangle zone, DateTime at)> _dropTarget = new();

    // Programm-Regeln (immer auf einer Hälfte öffnen)
    private readonly HashSet<IntPtr> _ruleDone = new();

    // Layout-Schnappschuss (Standby / Monitor-Aus)
    private Dictionary<IntPtr, Rectangle> _snapshot = new();

    private readonly HashSet<IntPtr> _zoomed = new();
    private readonly Dictionary<IntPtr, bool> _lastSide = new();       // zuletzt links (true) / rechts
    private readonly Dictionary<IntPtr, (long style, Rectangle rect)> _lastNormal = new(); // zuletzt mit Titelleiste
    private readonly HashSet<IntPtr> _borderlessFull = new();         // … davon ohne Titelleiste (Browser, Player)
    private readonly Dictionary<IntPtr, bool> _halfFull = new();       // Vollbild auf Hälfte gezwungen
    private readonly Dictionary<IntPtr, DateTime> _fullFix = new();
    private readonly HashSet<IntPtr> _busy = new();
    private readonly Dictionary<IntPtr, Rectangle> _original = new(); // Fensterrechteck vor dem Andocken
    private readonly Dictionary<IntPtr, Rectangle> _zoneOf = new();   // angedockte Zone (sichtbarer Rahmen)

    public ZoneManager(Func<Layout> layout, Func<AppConfig> cfg, GameManager games)
    {
        _layout = layout;
        _cfg = cfg;
        _games = games;
        _locDelegate = OnLocationChange;
        _hook = HookLocation(0);
        _moveDelegate = OnMoveSize;
        _moveHook = Native.SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero, _moveDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        _showDelegate = OnShow;
        _showHook = Native.SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW,
            IntPtr.Zero, _showDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        _dragTimer.Tick += (_, _) => OnDragTick();
        _insideTimer.Tick += (_, _) => StepInside();
    }

    private IntPtr HookLocation(uint pid) =>
        Native.SetWinEventHook(Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero, _locDelegate, pid, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);

    /// <summary>
    /// Spielmodus: Windows meldet „Position geändert“ für jede Mausbewegung und jedes Fenster im System –
    /// hunderte bis tausende Male pro Sekunde. Solange ein Spiel vorne ist, hören wir nur noch auf das Spiel
    /// selbst und holen danach nach, was in der Zwischenzeit passiert ist.
    /// </summary>
    public void SetGameMode(uint gamePid)
    {
        if (_gameHook != IntPtr.Zero) { Native.UnhookWinEvent(_gameHook); _gameHook = IntPtr.Zero; }
        if (gamePid != 0)
        {
            if (_hook != IntPtr.Zero) { Native.UnhookWinEvent(_hook); _hook = IntPtr.Zero; }
            _gameHook = HookLocation(gamePid);
        }
        else if (_hook == IntPtr.Zero)
        {
            _hook = HookLocation(0);
            CatchUp();
        }
    }

    /// <summary>Nach dem Spielmodus: maximierte bzw. Vollbild-Fenster prüfen, deren Meldung wir verpasst haben.</summary>
    private void CatchUp()
    {
        try
        {
            foreach (var h in Win.AppWindows().ToList())
                if (Native.IsWindow(h)) CheckWindow(h);
        }
        catch (Exception ex) { Log.Write("Spielmodus – Nachholen: " + ex.Message); }
    }

    private void OnLocationChange(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
    {
        Perf.Count("Position geändert (Windows)");
        if (idObject != Native.OBJID_WINDOW || idChild != 0 || h == IntPtr.Zero) return;
        Perf.Run("Fensterbewegung", () => CheckWindow(h));
    }

    private void CheckWindow(IntPtr h)
    {
        if (_games.IsGameWindow(h))
        {
            _games.OnGameMoved(h);
            return;
        }

        if (HandleFullscreen(h)) return;

        if (!Native.IsZoomed(h))
        {
            _zoomed.Remove(h);
            return;
        }

        if (!_cfg().InterceptMaximize) return;
        if (!_zoomed.Add(h) || _busy.Contains(h)) return;
        if (!IsEligible(h)) return;

        _ = HandleNativeMaximize(h);
    }

    // ---------------- Vollbild (z. B. YouTube) nur auf der eigenen Hälfte ----------------

    /// <summary>
    /// Ein Fenster, das sich auf den ganzen Monitor legt (Vollbild-Video, F11 …), wird auf die Hälfte
    /// verkleinert, auf der es vorher lag. Gibt true zurück, wenn das Fenster damit erledigt ist.
    /// </summary>
    private bool HandleFullscreen(IntPtr h)
    {
        var lay = _layout();
        if (Native.GetAncestor(h, Native.GA_ROOT) != h || !Native.IsWindowVisible(h) || Native.IsIconic(h)) return false;
        var r = Win.Rect(h);

        // Vollbild = deckt den ganzen Monitor ab und hat keine Titelleiste.
        // (Firefox/Chrome melden sich im Vollbild teils als "maximiert" – das ist egal.)
        bool noCaption = (Win.Style(h) & Native.WS_CAPTION) != Native.WS_CAPTION;
        bool coversMonitor = Covers(r) && (noCaption || !Native.IsZoomed(h));
        if (!coversMonitor)
        {
            // Normale Lage merken, damit wir später wissen, auf welche Hälfte das Vollbild gehört
            if (r.Width > 0 && r.Width < lay.Monitor.Width)
            {
                _lastSide[h] = Win.Center(r).X < lay.SplitX;
                if (!noCaption && !Native.IsZoomed(h)) _lastNormal[h] = (Win.Style(h), r);
            }
            if (!_fullFix.ContainsKey(h) && _halfFull.TryGetValue(h, out var side) && r != FullZone(h, side))
                EndFullscreen(h); // Vollbild verlassen
            else if (!_fullFix.ContainsKey(h) && LeftFullscreen(h)) EndFullscreen(h);
            return false;
        }

        if (!_cfg().HalfFullscreen) return false;
        if (Win.IsOwnProcess(h) || Win.IsShellWindow(h)) return false;
        if ((Win.ExStyle(h) & Native.WS_EX_TOOLWINDOW) != 0 && !PlayerExes.Contains(Win.ExeName(h))) return false;
        if (IsOverlay(h)) return false;
        if (_cfg().IsIgnored(Win.ExeName(h))) return false;
        if (_halfFull.ContainsKey(h) && _fullFix.ContainsKey(h)) return true; // Nachkorrektur läuft schon

        bool left = _lastSide.TryGetValue(h, out var l) ? l : SideOfProgram(h) ?? Cursor.Position.X < lay.SplitX;
        Log.Write($"Vollbild auf Hälfte: {Win.ExeName(h)} {Win.ClassName(h)} zoomed={Native.IsZoomed(h)} → {(left ? "links" : "rechts")}");
        _halfFull[h] = left;
        if (noCaption) _borderlessFull.Add(h); else _borderlessFull.Remove(h);
        _fullFix[h] = DateTime.UtcNow;
        _ = KeepOnHalf(h, left);
        return true;
    }

    /// <summary>
    /// Manche Player (Windows Media Player) öffnen für das Vollbild ein neues Fenster. Es gehört auf die Hälfte,
    /// auf der das eigentliche Programmfenster liegt.
    /// </summary>
    private bool? SideOfProgram(IntPtr h)
    {
        uint pid = Win.Pid(h);
        var lay = _layout();
        foreach (var w in Win.AppWindows())
        {
            if (w == h || !Native.IsWindow(w) || Native.IsIconic(w) || Win.Pid(w) != pid) continue;
            var r = Win.VisibleRect(w);
            if (r.Width > 100 && r.Width < lay.Monitor.Width) return Win.Center(r).X < lay.SplitX;
        }
        return null;
    }

    /// <summary>
    /// Browser stellen ihr Vollbild nach dem ersten Verkleinern oft noch einmal auf den ganzen Monitor
    /// (Übergangsanimation). Deshalb ~2 s lang immer wieder auf die Hälfte legen, bis es liegen bleibt.
    /// </summary>
    private async Task KeepOnHalf(IntPtr h, bool left)
    {
        bool retry = false, fights = false;
        try
        {
            MakePlain(h);
            ChromiumFullscreen.Hold(h);
            int stable = 0, captioned = 0;
            for (int i = 0; i < 60 && stable < 6; i++)
            {
                if (!Native.IsWindow(h) || !_halfFull.ContainsKey(h)) return;
                // Beim Umschalten haben Browser kurz noch oder schon wieder eine Titelleiste – erst wenn das so bleibt,
                // ist das Vollbild wirklich beendet
                if ((Win.Style(h) & Native.WS_CAPTION) != Native.WS_CAPTION) { _borderlessFull.Add(h); captioned = 0; }
                else if (_borderlessFull.Contains(h) && ++captioned >= 5)
                {
                    EndFullscreen(h);
                    return;
                }
                if (captioned > 0)
                {
                    await Task.Delay(50);
                    continue;
                }
                var lay = _layout();
                var zone = FullZone(h, left); // Hälfte über der Taskleiste (oder volle Höhe)
                var r = Win.Rect(h);
                if (r == zone)
                {
                    if (++stable == 1) FullscreenChanged?.Invoke(); // Leiste gleich dahinter legen
                }
                else if (Covers(r) || r.Width > zone.Width)
                {
                    stable = 0;
                    ForceSize(h, zone);
                }
                else
                {
                    EndFullscreen(h); // Vollbild wurde verlassen
                    return;
                }
                await Task.Delay(50);
            }
            if (stable < 6)
            {
                fights = true;
                var exe = Win.ExeName(h);
                if (!NeedsFullHeight(exe) && exe.Length > 0 && Native.IsWindow(h) && _halfFull.ContainsKey(h))
                {
                    // Kampf erkannt (z. B. Edge): ab jetzt für dieses Programm die volle Höhe nutzen
                    Log.Write($"Vollbild: {exe} wehrt sich – nutze ab jetzt die volle Höhe");
                    var cfg = _cfg();
                    cfg.FullHeightFullscreen.Add(exe);
                    cfg.Save();
                    retry = true;
                }
                else
                {
                    Log.Write($"Vollbild: {exe} wehrt sich gegen die Hälfte ({Win.Rect(h)})");
                    await TryLater(h, left);
                }
            }
        }
        finally
        {
            _fullFix.Remove(h);
        }
        FullscreenChanged?.Invoke();
        if (retry)
        {
            _fullFix[h] = DateTime.UtcNow;
            await KeepOnHalf(h, left);
        }
        else if (!fights)
        {
            // Während der Nachkorrektur gemeldete Änderungen wurden übersprungen: liegt es doch noch
            // über dem ganzen Monitor, von vorne
            foreach (var ms in new[] { 150, 500, 1000 })
            {
                await Task.Delay(ms);
                if (!Native.IsWindow(h) || _fullFix.ContainsKey(h)) return;
                if (Covers(Win.Rect(h)) && HandleFullscreen(h)) return;
            }
        }
    }

    /// <summary>Über dem ganzen Monitor? Chrome und Edge machen ihr Vollbild im Hintergrund unten einen Pixel kürzer.</summary>
    private bool Covers(Rectangle r)
    {
        var mon = _layout().Monitor;
        mon.Height -= 1;
        return r.Contains(mon);
    }

    /// <summary>
    /// Vollbild-Fenster verkleinern. Chrome und Edge lehnen das auf Rückfrage ab (WM_WINDOWPOSCHANGING) und setzen
    /// wieder die Monitorgröße – deshalb ohne Rückfrage.
    /// </summary>
    private static void ForceSize(IntPtr h, Rectangle zone)
    {
        Native.SetWindowPos(h, IntPtr.Zero, zone.X, zone.Y, zone.Width, zone.Height,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_FRAMECHANGED | 0x0400 /* SWP_NOSENDCHANGING */);
        if (Program.TestMode) Log.Write($"TEST Größe {zone} → {Win.Rect(h)}");
    }

    /// <summary>
    /// Direkt nach dem Programmstart sind Browser oft so beschäftigt, dass sie die neue Größe verwerfen.
    /// Später noch zweimal je einen einzelnen Versuch (kein Dauerkampf, der flackern würde).
    /// </summary>
    private async Task TryLater(IntPtr h, bool left)
    {
        foreach (var ms in new[] { 1200, 3000 })
        {
            await Task.Delay(ms);
            if (!Native.IsWindow(h) || !_halfFull.ContainsKey(h) || !Covers(Win.Rect(h))) return;
            var zone = FullZone(h, left);
            ForceSize(h, zone);
            await Task.Delay(400);
            if (Win.Rect(h) == zone) return;
        }
    }

    private static readonly HashSet<string> PlayerExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "wmplayer.exe", "vlc.exe", "mpc-hc.exe", "mpc-hc64.exe", "mpc-be.exe", "mpc-be64.exe", "mpv.exe", "mpvnet.exe",
        "potplayer.exe", "potplayermini.exe", "potplayermini64.exe", "kmplayer.exe", "kmplayer64.exe", "smplayer.exe",
        "microsoft.media.player.exe", "jellyfinmediaplayer.exe", "plex.exe", "kodi.exe",
    };

    private static readonly HashSet<string> OverlayExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "gamebar.exe", "gamebarftserver.exe", "searchhost.exe", "startmenuexperiencehost.exe",
        "shellexperiencehost.exe", "textinputhost.exe", "lockapp.exe",
    };

    /// <summary>
    /// Overlays (Xbox Game Bar, Windows-Oberflächen, durchklickbare Einblendungen) decken den Monitor
    /// absichtlich ab – die dürfen nicht auf eine Hälfte verkleinert werden.
    /// </summary>
    private bool IsOverlay(IntPtr h)
    {
        if (Win.IsCloaked(h)) return true;
        var cls = Win.ClassName(h);
        if (cls == "Windows.UI.Core.CoreWindow") return true;
        // Store-Apps (z. B. der neue Windows Media Player): erlaubt, wenn das Fenster vorher normal groß war.
        // Die Game Bar und andere Einblendungen decken den Monitor von Anfang an ab.
        if (cls == "ApplicationFrameWindow") return !_lastSide.ContainsKey(h) || Win.Title(h).Length == 0;
        long ex = Win.ExStyle(h);
        if ((ex & 0x20 /* WS_EX_TRANSPARENT */) != 0) return true;
        return OverlayExes.Contains(Win.ExeName(h));
    }

    /// <summary>Hat ein randloses Vollbild-Fenster seine Titelleiste zurück? Dann wurde das Vollbild verlassen.</summary>
    private bool LeftFullscreen(IntPtr h) =>
        _borderlessFull.Contains(h) && (Win.Style(h) & Native.WS_CAPTION) == Native.WS_CAPTION;

    /// <summary>
    /// Vollbild beendet: War das Fenster angedockt, wieder genau einpassen – normale Fenster haben unsichtbare
    /// Ränder, ohne Korrektur bliebe links und rechts ein schmaler Streifen vom Desktop sichtbar.
    /// </summary>
    private void EndFullscreen(IntPtr h)
    {
        _halfFull.Remove(h);
        _borderlessFull.Remove(h);
        ChromiumFullscreen.Release(h);
        Log.Write($"Vollbild beendet: {Win.ExeName(h)} {Win.VisibleRect(h)}");
        if (_zoneOf.TryGetValue(h, out var zone)) _ = Refit(h, zone);
        else _ = RestoreFloating(h);
        FullscreenChanged?.Invoke();
    }

    /// <summary>Ein Vollbild auf einer Hälfte hat begonnen oder aufgehört (für die Taskleiste dort).</summary>
    public event Action? FullscreenChanged;

    /// <summary>
    /// Vollbild, das auf dieser Hälfte gerade ganz oben liegt (sonst 0) – auch wenn nebenan in einem anderen
    /// Fenster gearbeitet wird. Die Taskleiste dort bleibt solange dahinter.
    /// </summary>
    public IntPtr FullscreenOn(bool left)
    {
        if (_halfFull.Count == 0 && _stretched.Count == 0) return IntPtr.Zero;
        var lay = _layout();
        var half = left ? lay.LeftZone : lay.RightZone;
        IntPtr full = IntPtr.Zero;
        foreach (var (h, side) in _halfFull)
            if (side == left && Native.IsWindowVisible(h) && !Native.IsIconic(h) && IsHalfFullscreen(h)) full = h;
        foreach (var h in _stretched.Keys)
            if (_stretched[h].left == left && Native.IsWindowVisible(h) && !Native.IsIconic(h)) full = h;
        if (full == IntPtr.Zero) return IntPtr.Zero;

        // Eigenes Fenster (Startmenü, Einstellungen …) auf dieser Hälfte vorne: Leiste zeigen
        var fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero && Win.IsOwnProcess(fg) && Native.IsWindowVisible(fg) && Win.Rect(fg).IntersectsWith(half)) return IntPtr.Zero;

        if ((Win.ExStyle(full) & Native.WS_EX_TOPMOST) != 0) return full;
        foreach (var w in Win.AppWindows()) // von vorne nach hinten
        {
            if (w == full) return full;
            if (!Native.IsWindow(w) || Native.IsIconic(w)) continue;
            var part = Rectangle.Intersect(Win.VisibleRect(w), half);
            if (part.Width > 8 && part.Height > 8) return IntPtr.Zero; // anderes Fenster liegt über dem Video
        }
        return full;
    }

    // ---- Firefox: Vollbild im normalen Fenster auf die volle Höhe ziehen ----

    private readonly Dictionary<IntPtr, (bool left, Rectangle back, Rectangle set)> _stretched = new();
    private readonly System.Windows.Forms.Timer _insideTimer = new() { Interval = 200 };
    private int _insideSeen;

    /// <summary>Regelmäßig aufrufen: Die genaue Überwachung läuft nur, solange Firefox vorne ist.</summary>
    public void WatchInside()
    {
        if (!_insideTimer.Enabled && (_stretched.Count > 0 || InsideCandidate() != IntPtr.Zero)) _insideTimer.Start();
    }

    private IntPtr InsideCandidate()
    {
        if (!_cfg().HalfFullscreen || !OverTaskbar) return IntPtr.Zero;
        var h = Native.GetForegroundWindow();
        return h != IntPtr.Zero && Win.ClassName(h) == "MozillaWindowClass" && !Native.IsIconic(h) && !Native.IsZoomed(h)
            && !_halfFull.ContainsKey(h) && !_games.IsGameWindow(h) && !_cfg().IsIgnored(Win.ExeName(h)) ? h : IntPtr.Zero;
    }

    private void StepInside()
    {
        try
        {
            foreach (var (h, s) in _stretched.ToList())
            {
                if (!Native.IsWindow(h)) { EndStretch(h); continue; }
                if (Native.IsIconic(h)) continue;
                var now = Win.VisibleRect(h);
                if (!Win.Near(now, s.set, Tolerance)) { EndStretch(h); continue; } // inzwischen anders angeordnet
                if (OverTaskbar)
                {
                    if (IsFullscreenInsideWindow(h, now, 150)) continue;
                    // Maus ganz oben: Firefox blendet bei F11 die Tabs nur vorübergehend ein
                    var top = now with { Height = (int)(130 * Scale) };
                    if (Native.GetForegroundWindow() == h && top.Contains(Cursor.Position)) continue;
                }
                Win.SnapTo(h, _zoneOf.TryGetValue(h, out var zone) ? zone : s.back);
                EndStretch(h);
            }

            var c = InsideCandidate();
            if (c == IntPtr.Zero)
            {
                _insideSeen = 0;
                if (_stretched.Count == 0) _insideTimer.Stop();
                return;
            }
            if (_stretched.ContainsKey(c)) return;

            var lay = _layout();
            var r = Win.VisibleRect(c);
            bool left = Win.Center(r).X < lay.SplitX;
            var half = left ? lay.LeftZone : lay.RightZone;
            var work = lay.WorkFor(left);
            if (work == half || !Win.Near(r, work, Math.Max(Tolerance, 12)) && !Win.Near(r, half, Tolerance)
                || !IsFullscreenInsideWindow(c, r, 150))
            {
                _insideSeen = 0;
                return;
            }
            if (++_insideSeen < 2) return; // kurze Fehlmessung beim Umschalten ausschließen
            _insideSeen = 0;
            MakePlain(c);
            Win.SnapTo(c, half);
            _stretched[c] = (left, work, half);
            Log.Write($"Vollbild im Fenster: {Win.ExeName(c)} volle Höhe → {Win.VisibleRect(c)}");
            FullscreenChanged?.Invoke();
        }
        catch (Exception ex) { Log.WriteLimited("inside", "Vollbild im Fenster: " + ex); }
    }

    private void EndStretch(IntPtr h)
    {
        _stretched.Remove(h);
        Log.Write("Vollbild im Fenster beendet");
        FullscreenChanged?.Invoke();
    }

    /// <summary>Wie <see cref="Refit"/>, für Fenster, die vorher frei auf dem Bildschirm lagen.</summary>
    private async Task RestoreFloating(IntPtr h)
    {
        await Task.Delay(300);
        if (!Native.IsWindow(h) || Native.IsIconic(h) || Native.IsZoomed(h) || _halfFull.ContainsKey(h)) return;
        if ((Win.Style(h) & Native.WS_CAPTION) == Native.WS_CAPTION || !RestoreCaption(h)) return;
        var r = _lastNormal[h].rect;
        Native.SetWindowPos(h, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// VLC und andere Qt-Programme halten ihr Vollbild für beendet, sobald es auf eine Hälfte verkleinert wird, und
    /// holen sich die Titelleiste beim echten Verlassen deshalb nicht zurück. Dann stellen wir sie wieder her.
    /// </summary>
    private bool RestoreCaption(IntPtr h)
    {
        if (!Win.ClassName(h).StartsWith("Qt") || !_lastNormal.TryGetValue(h, out var last)) return false;
        const long state = 0x10000000 | 0x01000000 | 0x20000000; // sichtbar, maximiert, minimiert: unverändert lassen
        Native.SetWindowLongPtr(h, Native.GWL_STYLE, (IntPtr)((last.style & ~state) | (Win.Style(h) & state)));
        Native.SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
            Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_FRAMECHANGED);
        Log.Write($"Titelleiste wiederhergestellt: {Win.ExeName(h)}");
        return true;
    }

    private async Task Refit(IntPtr h, Rectangle zone)
    {
        // Browser und VLC stellen ihre alte Größe teils erst nach und nach wieder her
        foreach (var ms in new[] { 60, 250, 600, 1000 })
        {
            await Task.Delay(ms);
            if ((Native.GetAsyncKeyState(0x01) & 0x8000) != 0) return; // wird gerade mit der Maus angefasst
            if (!Native.IsWindow(h) || Native.IsIconic(h) || Native.IsZoomed(h) || _halfFull.ContainsKey(h)) return;
            if ((Win.Style(h) & Native.WS_CAPTION) != Native.WS_CAPTION && !RestoreCaption(h)) return; // schon wieder Vollbild
            if (!_zoneOf.TryGetValue(h, out var now) || now != zone) return; // inzwischen anders angeordnet
            var r = Win.VisibleRect(h);
            if (Math.Abs(r.X - zone.X) > 60 || Math.Abs(r.Right - zone.Right) > 60 || Math.Abs(r.Y - zone.Y) > 60) return; // selbst verschoben
            if (Win.Near(r, zone, 3)) continue;
            Win.SnapTo(h, zone);
            Log.Write($"Einpassen nach Vollbild: {Win.ExeName(h)} {r} → {Win.VisibleRect(h)}");
        }
    }

    /// <summary>
    /// Läuft vorne ein Vollbild auf einer Hälfte und liegt auf der anderen kein Fenster?
    /// Dann diese leere Hälfte (sonst null). Minimierte Fenster zählen nicht.
    /// </summary>
    public Rectangle? EmptyHalfBesideFullscreen()
    {
        foreach (var (h, left) in _halfFull)
            if (!_fullFix.ContainsKey(h) && Native.IsWindowVisible(h) && !Native.IsIconic(h) && IsHalfFullscreen(h))
                return EmptyHalfBeside(h, left);

        // Firefox mit „full-screen-api.ignore-widgets“: Vollbild bleibt im normalen Fenster
        var lay = _layout();
        foreach (var h in Win.AppWindows())
        {
            if (!Native.IsWindow(h) || Native.IsIconic(h) || Win.ClassName(h) != "MozillaWindowClass") continue;
            var r = Win.VisibleRect(h);
            bool left = Win.Center(r).X < lay.SplitX;
            var half = left ? lay.LeftZone : lay.RightZone;
            if (r.Width < half.Width * 0.9 || r.Height < half.Height * 0.85 || r.Width > half.Width + 16) continue;
            if (EmptyHalfBeside(h, left) is { } other && IsFullscreenInsideWindow(h, r)) return other;
        }
        return null;
    }

    private Rectangle? EmptyHalfBeside(IntPtr h, bool left)
    {
        // Anderes Programm vorne (z. B. über dem Video)? Dann wird gerade gearbeitet.
        var fg = Native.GetForegroundWindow();
        // (Das Hauptfenster eines Players, dem das Vollbild-Fenster gehört, zählt nicht als anderes Programm.)
        if (fg != h && fg != IntPtr.Zero && fg != Native.GetWindow(h, Native.GW_OWNER) && Win.IsAppWindow(fg, includeOwn: true)) return null;

        var other = left ? _layout().RightZone : _layout().LeftZone;
        foreach (var w in Win.AppWindows())
        {
            if (w == h || !Native.IsWindow(w) || Native.IsIconic(w)) continue;
            var part = Rectangle.Intersect(Win.VisibleRect(w), other);
            if (part.Width > 8 && part.Height > 8) return null; // unsichtbare Fensterränder ignorieren
        }
        return other;
    }

    private (IntPtr h, long at, bool full, int captionX) _insideFull;

    /// <summary>
    /// Im Vollbild blendet Firefox Tabs und Leisten aus. Von außen erkennbar daran, dass sich das Fenster oben
    /// nirgends mehr anfassen und verschieben lässt (WM_NCHITTEST meldet keine Titelleiste mehr).
    /// </summary>
    private bool IsFullscreenInsideWindow(IntPtr h, Rectangle r, int maxAge = 400)
    {
        long now = Environment.TickCount64;
        bool same = _insideFull.h == h;
        if (same && now - _insideFull.at < maxAge) return _insideFull.full;

        const int HTCAPTION = 2;
        int y = r.Top + (int)(14 * Scale);
        // Zuletzt gefundene Stelle zuerst – im normalen Betrieb genügt so eine einzige Abfrage
        int known = same ? _insideFull.captionX : 0;
        if (known > 0 && HitTest(h, r.Right - known, y) == HTCAPTION)
        {
            _insideFull = (h, now, false, known);
            return false;
        }
        // Links neben den Fensterknöpfen ist im normalen Fenster immer ein Stück freie Titelleiste
        for (int dx = 140; dx <= 380; dx += 12)
        {
            int off = (int)(dx * Scale), hit = HitTest(h, r.Right - off, y);
            if (hit < 0) // gerade beschäftigt: beim bisherigen Stand bleiben
            {
                _insideFull = (h, now, same && _insideFull.full, known);
                return _insideFull.full;
            }
            if (hit == HTCAPTION)
            {
                _insideFull = (h, now, false, off);
                return false;
            }
        }
        if (!same || !_insideFull.full) Log.Write($"Vollbild im Fenster erkannt: {Win.ExeName(h)}");
        _insideFull = (h, now, true, known);
        return true;
    }

    private static int HitTest(IntPtr h, int x, int y) =>
        Native.SendMessageTimeout(h, 0x0084 /* WM_NCHITTEST */, IntPtr.Zero, (IntPtr)((y << 16) | (x & 0xFFFF)), 0x0002 /* ABORTIFHUNG */, 50, out var r) == IntPtr.Zero
            ? -1 : (int)r;

    /// <summary>Fenster ist gerade "Vollbild auf einer Hälfte" (Leiste dort soll dahinter).</summary>
    public bool IsHalfFullscreen(IntPtr h)
    {
        if (_stretched.ContainsKey(h)) return true;
        if (LeftFullscreen(h)) return false;
        if (!_halfFull.TryGetValue(h, out var left)) return false;
        return Win.Rect(h) == FullZone(h, left);
    }

    /// <summary>Ziel für Vollbild auf einer Hälfte: über der Leiste, oder volle Höhe für Programme, die sich sonst wehren.</summary>
    private Rectangle FullZone(IntPtr h, bool left)
    {
        var lay = _layout();
        return NeedsFullHeight(Win.ExeName(h)) ? (left ? lay.LeftZone : lay.RightZone) : lay.WorkFor(left);
    }

    /// <summary>Die Taskleiste von Windows bliebe über dem Video liegen – deshalb nur mit der eigenen.</summary>
    private bool OverTaskbar => _cfg().FullscreenOverTaskbar && _cfg().HideWindowsTaskbar;

    private bool NeedsFullHeight(string exe) => OverTaskbar ||
        _cfg().FullHeightFullscreen.Any(e => AppConfig.Normalize(e) == AppConfig.Normalize(exe));

    private async Task HandleNativeMaximize(IntPtr h)
    {
        _busy.Add(h);
        try
        {
            await Task.Delay(30); // Maximier-Animation durchlaufen lassen
            if (!Native.IsWindow(h) || !Native.IsZoomed(h)) return;

            var normal = NormalRect(h);

            // Zweites Maximieren eines angedockten Fensters = zurück zur Originalgröße
            if (_zoneOf.TryGetValue(h, out var zone) && _original.TryGetValue(h, out var orig)
                && Win.Near(normal, Inflate(zone), Tolerance * 2))
            {
                Undock(h, orig);
                Forget(h);
                return;
            }

            // Direkt nach dem Ziehen an den oberen Rand gilt die Hälfte unter der Maus
            var target = _dropTarget.TryGetValue(h, out var drop) && (DateTime.UtcNow - drop.at).TotalSeconds < 2
                ? drop.zone
                : _layout().WorkFor(Win.Center(normal));
            Dock(h, target, normal);
            Remember(h);
        }
        finally
        {
            _busy.Remove(h);
        }
    }

    // Grobe Annahme für den Vergleich: Fensterrechteck = sichtbarer Rahmen + unsichtbare Ränder
    private static Rectangle Inflate(Rectangle r) => Rectangle.FromLTRB(r.Left - 8, r.Top, r.Right + 8, r.Bottom + 8);

    private bool IsEligible(IntPtr h)
    {
        if (Native.GetAncestor(h, Native.GA_ROOT) != h) return false;
        if (!Native.IsWindowVisible(h) || Win.IsOwnProcess(h) || Win.IsShellWindow(h)) return false;
        if ((Win.ExStyle(h) & Native.WS_EX_TOOLWINDOW) != 0) return false;
        if ((Win.Style(h) & Native.WS_THICKFRAME) == 0) return false; // nicht größenveränderbar
        if (Win.IsCloaked(h)) return false;
        if (_games.IsGameWindow(h)) return false;
        return !_cfg().IsIgnored(Win.ExeName(h));
    }

    // ---------------- Win+Pfeiltasten ----------------

    /// <summary>Gibt es ein passendes Fenster im Vordergrund? (Sonst bleibt Win+Pfeil bei Windows.)</summary>
    public bool CanHandleWinArrow() => _cfg().WinArrowKeys && ForegroundCandidate() != IntPtr.Zero;

    /// <summary>Für das Log: warum das Vordergrundfenster (nicht) übernommen wird.</summary>
    public string DescribeForeground()
    {
        var fg = Native.GetForegroundWindow();
        var h = Native.GetAncestor(fg, Native.GA_ROOT);
        if (h == IntPtr.Zero) return "kein Fenster im Vordergrund";
        var reasons = new List<string>();
        if (!_cfg().WinArrowKeys) reasons.Add("Win+Pfeile in den Einstellungen aus");
        if (!Native.IsWindowVisible(h)) reasons.Add("unsichtbar");
        if (Win.IsOwnProcess(h)) reasons.Add("SplitDesk selbst");
        if (Win.IsShellWindow(h)) reasons.Add("Desktop/Taskleiste");
        if ((Win.ExStyle(h) & Native.WS_EX_TOOLWINDOW) != 0) reasons.Add("Werkzeugfenster");
        if ((Win.Style(h) & Native.WS_THICKFRAME) == 0) reasons.Add("nicht größenveränderbar");
        if (Win.IsCloaked(h)) reasons.Add("verborgen (cloaked)");
        if (_games.IsGameWindow(h)) reasons.Add("Spiel");
        if (_cfg().IsIgnored(Win.ExeName(h))) reasons.Add("ignoriert");
        return $"{Win.ExeName(h)} [{Win.ClassName(h)}] → " + (reasons.Count == 0 ? "geeignet" : string.Join(", ", reasons));
    }

    /// <summary>
    /// Wie Windows mit zwei Monitoren – jede Hälfte ist ein "Monitor" mit zwei Spalten:
    /// Win+←/→: in die linke/rechte Spalte, weiter zur Nachbarhälfte bzw. zurück in die Ursprungsgröße ·
    /// Win+↑: ganze Hälfte · Win+↓: Ursprungsgröße bzw. minimieren · Win+Shift+←/→: auf die andere Hälfte.
    /// </summary>
    public void HandleWinArrow(Keys key, bool shift)
    {
        var h = ForegroundCandidate();
        if (h == IntPtr.Zero) return;
        var lay = _layout();
        var slot = CurrentSlot(h);
        Log.Write($"Win+{(shift ? "Shift+" : "")}{key}: {Win.ExeName(h)} Platz={(slot is { } sl ? $"{(sl.left ? "links" : "rechts")}/{sl.kind}" : "keiner")}");
        bool onLeft = slot?.left ?? Win.Center(Win.VisibleRect(h)).X < lay.SplitX;

        if (shift)
        {
            // Auf die andere Hälfte, gleiche Art von Platz
            if (key is Keys.Left or Keys.Right)
            {
                bool toLeft = key == Keys.Left;
                if (toLeft != onLeft || slot == null) DockSlot(h, toLeft, slot?.kind ?? SlotKind.Full, assist: false);
                Remember(h);
            }
            return;
        }

        switch (key)
        {
            case Keys.Left:
                if (slot is null or (_, SlotKind.Full))
                    DockSlot(h, onLeft, SlotKind.ColLeft, assist: true);
                else if (slot.Value.kind == SlotKind.ColRight)
                    RestoreOrigin(h);                                       // wie Windows: zurück in die Mitte
                else if (!onLeft)
                    DockSlot(h, true, SlotKind.ColRight, assist: true);     // in die rechte Spalte der linken Hälfte
                break;

            case Keys.Right:
                if (slot is null or (_, SlotKind.Full))
                    DockSlot(h, onLeft, SlotKind.ColRight, assist: true);
                else if (slot.Value.kind == SlotKind.ColLeft)
                    RestoreOrigin(h);
                else if (onLeft)
                    DockSlot(h, false, SlotKind.ColLeft, assist: true);     // in die linke Spalte der rechten Hälfte
                break;

            case Keys.Up:
                if (slot is not (_, SlotKind.Full)) DockSlot(h, onLeft, SlotKind.Full, assist: false);
                break;

            case Keys.Down:
                if (slot != null) RestoreOrigin(h);
                else Native.ShowWindow(h, Native.SW_MINIMIZE);
                break;
        }
        if (key != Keys.Down) Remember(h);
    }

    /// <summary>Zur ursprünglichen Größe/Position zurück (falls bekannt).</summary>
    private void RestoreOrigin(IntPtr h)
    {
        Forget(h);
        if (_original.TryGetValue(h, out var orig)) Undock(h, orig);
        else
        {
            _zoneOf.Remove(h);
            _slotOf.Remove(h);
        }
    }

    // ---------------- Ziehen zum Andocken ----------------

    private void OnMoveSize(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != Native.OBJID_WINDOW || idChild != 0 || h == IntPtr.Zero) return;
        if (ev == EVENT_SYSTEM_MOVESIZESTART)
        {
            if (!_cfg().DragDock || !IsEligible(h)) return;
            _dragWin = h;
            _dragTarget = null;
            _onSplitSince = null;
            _dragTimer.Start();
        }
        else if (ev == EVENT_SYSTEM_MOVESIZEEND)
        {
            if (h == _dragWin) EndDrag(h);
            else _ = CorrectWindowsSnap(h);
        }
    }

    private void OnDragTick()
    {
        if (_dragWin == IntPtr.Zero || !Native.IsWindow(_dragWin))
        {
            StopDrag();
            return;
        }
        // Maustaste losgelassen, ohne dass MOVESIZEEND kam → aufräumen
        if ((Native.GetAsyncKeyState(0x01) & 0x8000) == 0 && (Native.GetAsyncKeyState(0x02) & 0x8000) == 0)
        {
            EndDrag(_dragWin);
            return;
        }

        var lay = _layout();
        var p = Cursor.Position;
        bool nearTop = lay.Monitor.Contains(p) && p.Y <= lay.Monitor.Top + 8;
        bool left = p.X < lay.SplitX;

        // Oben an einer Hälfte: Auswahl "ganze Hälfte / linke Spalte / rechte Spalte" einblenden
        if (nearTop && (!_picker.Visible || _picker.LeftHalf != left))
            _picker.ShowFor(lay.WorkFor(left), left, Scale);

        Rectangle? target = null;
        if (_picker.Visible)
        {
            var kind = _picker.HitTest(p);
            _picker.SetHover(kind);
            if (kind is { } k) target = lay.Slot(_picker.LeftHalf, k);
            else if (nearTop) target = lay.Slot(left, SlotKind.Full);
            // Weit genug weggezogen → Auswahl wieder ausblenden
            if (kind == null && !nearTop && p.Y > _picker.Bounds.Bottom + (int)(120 * Scale)) _picker.Hide();
        }

        // Ränder wie bei zwei Monitoren: außen = äußere Spalte, Trennlinie (kurz verweilen) = innere Spalte
        if (target == null && lay.Monitor.Contains(p))
        {
            int edge = (int)(6 * Scale);
            if (p.X <= lay.Monitor.Left + edge)
                target = lay.Slot(true, SlotKind.ColLeft);
            else if (p.X >= lay.Monitor.Right - 1 - edge)
                target = lay.Slot(false, SlotKind.ColRight);
            else if (Math.Abs(p.X - lay.SplitX) <= edge)
            {
                _onSplitSince ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - _onSplitSince.Value).TotalMilliseconds >= 300)
                    target = p.X < lay.SplitX ? lay.Slot(true, SlotKind.ColRight) : lay.Slot(false, SlotKind.ColLeft);
            }
        }
        if (Math.Abs(p.X - lay.SplitX) > (int)(6 * Scale)) _onSplitSince = null;

        if (target == _dragTarget) return;
        _dragTarget = target;
        if (target is { } t) _preview.ShowAt(t, _dragWin);
        else _preview.HideNow();
    }

    private void StopDrag()
    {
        _dragTimer.Stop();
        _preview.HideNow();
        if (_picker.Visible) _picker.Hide();
        _dragWin = IntPtr.Zero;
        _dragTarget = null;
    }

    private void EndDrag(IntPtr h)
    {
        var target = _dragTarget;
        StopDrag();
        Log.Write($"Ziehen beendet: {Win.ExeName(h)} → " +
                  (target is { } tz ? (_layout().SlotOf(tz) is { } sl ? $"{(sl.leftHalf ? "links" : "rechts")}/{sl.kind}" : tz.ToString()) : "kein Ziel"));
        if (target is { } zone)
        {
            _dropTarget[h] = (zone, DateTime.UtcNow);
            _ = DockAfterDrop(h, zone);
        }
        else
        {
            if (_slotOf.ContainsKey(h)) Forget(h); // aus dem Platz herausgezogen
            _ = CorrectWindowsSnap(h);
        }
    }

    private async Task DockAfterDrop(IntPtr h, Rectangle zone)
    {
        await Task.Delay(80); // Windows' eigenes Einrasten (oben = maximieren) erst abschließen lassen
        if (!Native.IsWindow(h) || _busy.Contains(h)) return;
        if (Native.IsZoomed(h)) return; // Maximieren-Abfang übernimmt mit dem gemerkten Ziel
        Dock(h, zone);
        Remember(h);
        if (_slotOf.TryGetValue(h, out var slot) && slot.kind != SlotKind.Full)
            _ = OfferSnapAssist(h, slot.left, slot.kind);
    }

    /// <summary>
    /// Windows rastet Fenster am linken/rechten Bildschirmrand auf die halbe Monitorbreite ein –
    /// das passt nicht genau zur eigenen Aufteilung/Taskleiste. Solche Fenster auf die Hälfte legen.
    /// </summary>
    private async Task CorrectWindowsSnap(IntPtr h)
    {
        if (!_cfg().DragDock) return;
        await Task.Delay(150);
        if (!Native.IsWindow(h) || Native.IsZoomed(h) || Native.IsIconic(h) || !IsEligible(h)) return;

        var lay = _layout();
        var wa = new Native.RECT();
        Native.SystemParametersInfo(Native.SPI_GETWORKAREA, 0, ref wa, 0);
        var work = wa.ToRectangle();
        int half = lay.Monitor.Width / 2;
        var winLeft = new Rectangle(lay.Monitor.Left, work.Top, half, work.Height);
        var winRight = new Rectangle(lay.Monitor.Right - half, work.Top, half, work.Height);

        var r = Win.VisibleRect(h);
        Rectangle? target = Win.Near(r, winLeft, 24) ? lay.WorkFor(true)
            : Win.Near(r, winRight, 24) ? lay.WorkFor(false)
            : null;
        // Passt schon genau (z. B. 50/50 mit Windows-Taskleiste) → nichts tun
        if (target is { } t && !Win.Near(r, t, 4)) Dock(h, t);
    }

    // ---------------- Programme immer auf einer Hälfte / am gemerkten Platz ----------------

    /// <summary>Platz für ein Programm: feste Regel, sonst (falls aktiv) der zuletzt genutzte Platz.</summary>
    private (bool left, SlotKind kind)? TargetFor(string exe, bool includeRemembered = true)
    {
        var cfg = _cfg();
        if (cfg.FindRule(exe) is { } rule) return (rule.OnLeft, rule.Kind);
        if (includeRemembered && cfg.RememberPlaces && exe.Length > 0
            && cfg.LastPlaces.TryGetValue(AppConfig.Normalize(exe), out var place))
            return AppConfig.ParsePlace(place);
        return null;
    }

    /// <summary>Nach einer Aktion des Nutzers: Platz für das Programm merken.</summary>
    private void Remember(IntPtr h)
    {
        var cfg = _cfg();
        if (!cfg.RememberPlaces || !_slotOf.TryGetValue(h, out var slot)) return;
        var exe = Win.ExeName(h);
        if (exe.Length == 0 || cfg.FindRule(exe) != null) return; // feste Regel geht vor
        var key = AppConfig.Normalize(exe);
        var place = AppConfig.PlaceKey(slot.left, slot.kind);
        if (cfg.LastPlaces.TryGetValue(key, out var old) && old == place) return;
        cfg.LastPlaces[key] = place;
        cfg.Save();
    }

    /// <summary>Nutzer hat das Fenster bewusst gelöst → beim nächsten Öffnen nicht andocken.</summary>
    private void Forget(IntPtr h)
    {
        var cfg = _cfg();
        if (cfg.LastPlaces.Remove(AppConfig.Normalize(Win.ExeName(h)))) cfg.Save();
    }

    private void OnShow(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != Native.OBJID_WINDOW || idChild != 0 || h == IntPtr.Zero) return;
        // Player, die für das Vollbild ein neues Fenster öffnen (das bewegt sich nicht mehr, wird also sonst übersehen).
        // Nur bekannte Player: Screenshot-Werkzeuge und Overlays decken den Monitor absichtlich ab.
        if (Win.Rect(h).Contains(_layout().Monitor) && PlayerExes.Contains(Win.ExeName(h)))
        {
            Perf.Run("Player-Vollbild", () => HandleFullscreen(h));
            return;
        }
        if (_ruleDone.Contains(h) || HeldByScene(h)) return;
        var cfg = _cfg();
        if (cfg.AppRules.Count == 0 && (!cfg.RememberPlaces || cfg.LastPlaces.Count == 0)) return;
        if (Native.GetAncestor(h, Native.GA_ROOT) != h) return;
        if (TargetFor(Win.ExeName(h)) == null) return;
        _ = ApplyRuleSoon(h);
    }

    private async Task ApplyRuleSoon(IntPtr h)
    {
        // Programme setzen ihre gespeicherte Position oft erst kurz nach dem Anzeigen
        foreach (int delay in new[] { 400, 1100 })
        {
            await Task.Delay(delay);
            if (!Native.IsWindow(h) || HeldByScene(h)) return;
            var target = TargetFor(Win.ExeName(h));
            if (target is not { } t || !Win.IsAppWindow(h) || !IsEligible(h)) continue;
            var zone = _layout().Slot(t.left, t.kind);
            if (IsDocked(h) && _zoneOf.TryGetValue(h, out var z) && z == zone) continue;
            if (Native.IsIconic(h)) continue;
            Dock(h, zone);
            _ruleDone.Add(h);
        }
    }

    /// <summary>
    /// Regeln auf bereits offene Fenster anwenden (beim Start bzw. wenn eine Regel neu/geändert ist).
    /// </summary>
    public void ApplyRules(string? onlyExe = null, bool includeRemembered = false)
    {
        var cfg = _cfg();
        if (cfg.AppRules.Count == 0 && !includeRemembered) return;
        var list = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (Win.IsAppWindow(h) && !Native.IsIconic(h)) list.Add(h);
            return true;
        }, IntPtr.Zero);

        foreach (var h in list)
        {
            var exe = Win.ExeName(h);
            if (onlyExe != null && AppConfig.Normalize(exe) != AppConfig.Normalize(onlyExe)) continue;
            var target = TargetFor(exe, includeRemembered);
            if (target is not { } t || !IsEligible(h)) continue;
            Dock(h, _layout().Slot(t.left, t.kind));
            _ruleDone.Add(h);
        }
    }

    // ---------------- Szenen ----------------

    private readonly HashSet<string> _held = new();

    /// <summary>Solange eine Szene hergestellt wird, gelten für ihre Programme weder feste noch gemerkte Plätze.</summary>
    public void HoldRules(IEnumerable<string> exes)
    {
        _held.Clear();
        _held.UnionWith(exes);
    }

    public void ReleaseRules() => _held.Clear();

    private bool HeldByScene(IntPtr h) => _held.Count > 0 && _held.Contains(Win.ExeName(h));

    /// <summary>Platz eines Fensters für eine Szene (siehe <see cref="SceneWindow.Place"/>).</summary>
    public string PlaceOf(IntPtr h)
    {
        if (_games.IsGameWindow(h)) return "Game";
        if (_halfFull.TryGetValue(h, out var left)) return AppConfig.PlaceKey(left, SlotKind.Full);
        if (_stretched.TryGetValue(h, out var s)) return AppConfig.PlaceKey(s.left, SlotKind.Full);
        if (Native.IsZoomed(h)) return "Max";
        if (IsDocked(h) && _slotOf.TryGetValue(h, out var slot)) return AppConfig.PlaceKey(slot.left, slot.kind);
        return _layout().SlotOf(Win.VisibleRect(h)) is { } same ? AppConfig.PlaceKey(same.leftHalf, same.kind) : "Free";
    }

    /// <summary>Richtiges Programmfenster (kein Startbild, kein kleiner Ladehinweis)?</summary>
    public bool IsReady(IntPtr h)
    {
        if (_games.IsGameWindow(h)) return true;
        var r = Win.Rect(h);
        return (Win.Style(h) & Native.WS_THICKFRAME) != 0 && r.Width >= 200 && r.Height >= 100 && !Win.IsCloaked(h);
    }

    /// <summary>Fenster für eine Szene an seinen Platz legen und nach vorne holen, ohne es zu aktivieren.</summary>
    public bool PutAt(IntPtr h, string place, Rectangle free)
    {
        if (place == "Game" || _games.IsGameWindow(h)) // Lage bestimmt die Spiele-Erkennung
        {
            if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
            Raise(h);
            return true;
        }
        if (_halfFull.ContainsKey(h) || _stretched.ContainsKey(h)) // laufendes Vollbild-Video nicht stören
        {
            Raise(h);
            return true;
        }
        _ruleDone.Add(h);
        bool ok;
        if (AppConfig.ParsePlace(place) is { } p)
        {
            var zone = _layout().Slot(p.left, p.kind);
            if (!Native.IsIconic(h) && IsDocked(h) && _zoneOf[h] == zone) ok = true;
            else if (Native.IsIconic(h) || IsEligible(h))
            {
                if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
                Dock(h, zone);
                ok = Win.Near(Win.VisibleRect(h), zone, 40);
            }
            else ok = false;
        }
        else if (place == "Max")
        {
            Native.ShowWindow(h, 3 /* SW_MAXIMIZE */);
            ok = true;
        }
        else
        {
            // Liegt der Platz wegen eines anderen Monitors außerhalb, bleibt das Fenster, wo es ist
            var mon = _layout().Monitor;
            if (free.Width < 50 || free.Height < 30 || !mon.IntersectsWith(free)) return false;
            if (Native.IsIconic(h) || Native.IsZoomed(h) || Win.Rect(h) != free) Undock(h, free);
            ok = Win.Near(Win.Rect(h), free, 40);
        }
        Raise(h);
        return ok;
    }

    public void Raise(IntPtr h) => Native.SetWindowPos(h, Native.HWND_TOP, 0, 0, 0, 0,
        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS);

    // ---------------- Layout merken / wiederherstellen ----------------

    /// <summary>Positionen aller normalen Fenster merken (nur bei intaktem Monitor aufrufen).</summary>
    public void TakeSnapshot()
    {
        var snap = new Dictionary<IntPtr, Rectangle>();
        Native.EnumWindows((h, _) =>
        {
            if (Win.IsAppWindow(h) && !Native.IsIconic(h) && !Native.IsZoomed(h) && !_games.IsGameWindow(h))
                snap[h] = Win.Rect(h);
            return true;
        }, IntPtr.Zero);
        _snapshot = snap;
    }

    /// <summary>Verschobene Fenster an ihre gemerkte Position zurücksetzen. Gibt die Anzahl zurück.</summary>
    public int RestoreSnapshot()
    {
        int moved = 0;
        foreach (var (h, r) in _snapshot.ToList())
        {
            if (!Native.IsWindow(h) || Native.IsIconic(h) || Native.IsZoomed(h)) continue;
            if (_halfFull.ContainsKey(h)) continue;
            if (Win.Rect(h) == r) continue;
            Native.SetWindowPos(h, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
            moved++;
        }
        return moved;
    }

    // ---- Koordinaten: WINDOWPLACEMENT nutzt Arbeitsbereichs-Koordinaten ----

    private static Point WorkOrigin()
    {
        var r = new Native.RECT();
        Native.SystemParametersInfo(Native.SPI_GETWORKAREA, 0, ref r, 0);
        return new Point(r.Left, r.Top);
    }

    private static Native.WINDOWPLACEMENT Placement(IntPtr h)
    {
        var wp = new Native.WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        Native.GetWindowPlacement(h, ref wp);
        return wp;
    }

    private static Rectangle NormalRect(IntPtr h)
    {
        var r = Placement(h).rcNormalPosition.ToRectangle();
        var o = WorkOrigin();
        r.Offset(o.X, o.Y);
        return r;
    }

    private static void SetNormal(IntPtr h, Rectangle screenRect)
    {
        var wp = Placement(h);
        var o = WorkOrigin();
        screenRect.Offset(-o.X, -o.Y);
        wp.flags = 0;
        wp.showCmd = Native.SW_SHOWNORMAL;
        wp.rcNormalPosition = Native.RECT.From(screenRect);
        Native.SetWindowPlacement(h, ref wp);
    }

    // ---- Andocken ----

    private void Dock(IntPtr h, Rectangle target, Rectangle? originalRect = null)
    {
        if (!IsDocked(h))
            _original[h] = originalRect ?? (Native.IsZoomed(h) ? NormalRect(h) : Win.Rect(h));

        MakePlain(h);
        SetNormal(h, target);
        Win.SnapTo(h, target); // unsichtbare Ränder ausgleichen
        _zoneOf[h] = target;
        var lay = _layout();
        _slotOf[h] = lay.SlotOf(target) ?? (Win.Center(target).X < lay.SplitX, SlotKind.Full);
    }

    /// <summary>Auf einen Platz legen; bei einer Spalte optional Snap Assist für die andere Spalte.</summary>
    private void DockSlot(IntPtr h, bool left, SlotKind kind, bool assist)
    {
        if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
        Dock(h, _layout().Slot(left, kind));
        if (assist && kind != SlotKind.Full) _ = OfferSnapAssist(h, left, kind);
    }

    /// <summary>Aktueller Platz eines angedockten Fensters (null = nicht angedockt).</summary>
    private (bool left, SlotKind kind)? CurrentSlot(IntPtr h) =>
        IsDocked(h) && _slotOf.TryGetValue(h, out var slot) ? slot : null;

    // ---------------- Snap Assist ----------------

    /// <summary>
    /// Nach dem Einrasten in eine Spalte: ist die andere Spalte der Hälfte frei, die übrigen Fenster
    /// als Vorschau anbieten – ein Klick legt das gewählte Fenster dort hin (wie bei Windows).
    /// </summary>
    private async Task OfferSnapAssist(IntPtr h, bool left, SlotKind kind)
    {
        await Task.Delay(150); // Fenster erst fertig einrasten lassen
        var other = kind == SlotKind.ColLeft ? SlotKind.ColRight : SlotKind.ColLeft;
        var area = _layout().Slot(left, other);

        // Schon belegt? Dann nichts anbieten.
        foreach (var (w, slot) in _slotOf)
            if (w != h && slot == (left, other) && Native.IsWindow(w) && !Native.IsIconic(w) && IsDocked(w)) return;

        var candidates = new List<IntPtr>();
        Native.EnumWindows((w, _) =>
        {
            if (w != h && Win.IsAppWindow(w) && IsEligible(w)) candidates.Add(w);
            return true;
        }, IntPtr.Zero);
        if (candidates.Count == 0) return;

        _assist.ShowIn(area, candidates, picked =>
        {
            DockSlot(picked, left, other, assist: false);
            Remember(picked);
            Native.SetForegroundWindow(picked);
        }, Scale);
    }

    // ---------------- Ränder ----------------

    private readonly HashSet<IntPtr> _plain = new(); // Fenster ohne Rahmen und runde Ecken

    private void MakePlain(IntPtr h)
    {
        if (!_plain.Add(h)) return;
        if (!Fx.PlainEdges(h, true)) Log.WriteLimited("edges", $"Rahmen entfernen geht nicht: {Win.ExeName(h)}");
    }

    /// <summary>Fenster, die nicht mehr angedockt sind, bekommen Rahmen und runde Ecken zurück.</summary>
    public void RestoreEdges(bool all = false)
    {
        foreach (var h in _plain.ToList())
        {
            if (!Native.IsWindow(h)) { _plain.Remove(h); continue; }
            if (!all && (Native.IsIconic(h) || IsDocked(h) || _halfFull.ContainsKey(h) || _stretched.ContainsKey(h))) continue;
            _plain.Remove(h);
            Fx.PlainEdges(h, false);
        }
    }

    /// <summary>
    /// Fenster, die schon genau auf einem Platz liegen (vor dem Start von SplitDesk angedockt oder vom Programm selbst
    /// dorthin gelegt), ebenfalls lückenlos einpassen.
    /// </summary>
    public void AdoptPlaced()
    {
        if ((Native.GetAsyncKeyState(0x01) & 0x8000) != 0) return; // wird vielleicht gerade verschoben
        foreach (var h in Win.AppWindows())
        {
            if (_plain.Contains(h) || _busy.Contains(h) || _halfFull.ContainsKey(h) || !Native.IsWindow(h) || Native.IsIconic(h) || Native.IsZoomed(h)
                || _layout().SlotOf(Win.VisibleRect(h)) is not { } slot || _games.IsGameWindow(h) || !IsEligible(h)) continue;
            var zone = _layout().Slot(slot.leftHalf, slot.kind);
            MakePlain(h);
            Win.SnapTo(h, zone);
            _zoneOf[h] = zone;
            _slotOf[h] = (slot.leftHalf, slot.kind);
        }
    }

    private void Undock(IntPtr h, Rectangle original)
    {
        _zoneOf.Remove(h);
        _slotOf.Remove(h);
        _original.Remove(h);
        SetNormal(h, original);
        RestoreEdges();
    }

    private bool IsDocked(IntPtr h) =>
        _zoneOf.TryGetValue(h, out var z) && Win.Near(Win.VisibleRect(h), z, Tolerance);

    private IntPtr ForegroundCandidate()
    {
        var h = Native.GetForegroundWindow();
        if (h == IntPtr.Zero) return IntPtr.Zero;
        h = Native.GetAncestor(h, Native.GA_ROOT);
        return IsEligible(h) ? h : IntPtr.Zero;
    }

    // ---- Hotkey-Aktionen ----

    public void DockForeground(bool left)
    {
        var h = ForegroundCandidate();
        if (h != IntPtr.Zero) DockWindow(h, left);
    }

    public void DockWindow(IntPtr h, bool left)
    {
        if (!IsEligible(h)) return;
        if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
        Dock(h, _layout().WorkFor(left));
        Remember(h);
    }

    public void ToggleForeground()
    {
        var h = ForegroundCandidate();
        if (h == IntPtr.Zero) return;
        if (IsDocked(h) && _original.TryGetValue(h, out var orig))
        {
            Undock(h, orig);
            Forget(h);
        }
        else
        {
            Dock(h, _layout().WorkFor(Win.Center(Win.VisibleRect(h))));
            Remember(h);
        }
    }

    public void RestoreForeground()
    {
        var h = ForegroundCandidate();
        if (h != IntPtr.Zero && _original.TryGetValue(h, out var orig))
        {
            Undock(h, orig);
            Forget(h);
        }
    }

    /// <summary>Beim Start bereits maximierte Fenster auf ihre Hälfte legen.</summary>
    public void DockExistingMaximized()
    {
        if (!_cfg().InterceptMaximize) return;
        var list = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (Win.IsAppWindow(h) && Native.IsZoomed(h) && IsEligible(h)) list.Add(h);
            return true;
        }, IntPtr.Zero);

        foreach (var h in list)
        {
            var normal = NormalRect(h);
            Dock(h, _layout().WorkFor(Win.Center(normal)), normal);
        }
    }

    /// <summary>Nach Änderung der Aufteilung angedockte Fenster neu ausrichten.</summary>
    public void Relayout()
    {
        var lay = _layout();
        foreach (var (h, zone) in _zoneOf.ToList())
        {
            // nur Fenster, die noch angedockt sind (weggezogene nicht zurückholen)
            if (!Native.IsWindow(h) || !IsDocked(h)) continue;
            // Gleichen Platz (Hälfte/Spalte) in der neuen Aufteilung
            Dock(h, _slotOf.TryGetValue(h, out var slot) ? lay.Slot(slot.left, slot.kind) : lay.WorkFor(Win.Center(zone)));
        }
    }

    public void Prune()
    {
        foreach (var h in _zoneOf.Keys.Where(k => !Native.IsWindow(k)).ToList())
        {
            _zoneOf.Remove(h);
            _original.Remove(h);
        }
        foreach (var h in _slotOf.Keys.Where(k => !Native.IsWindow(k)).ToList()) _slotOf.Remove(h);
        _zoomed.RemoveWhere(h => !Native.IsWindow(h));
        foreach (var h in _lastSide.Keys.Where(k => !Native.IsWindow(k)).ToList()) _lastSide.Remove(h);
        foreach (var h in _lastNormal.Keys.Where(k => !Native.IsWindow(k)).ToList()) _lastNormal.Remove(h);
        foreach (var h in _halfFull.Keys.Where(k => !Native.IsWindow(k)).ToList()) _halfFull.Remove(h);
        _borderlessFull.RemoveWhere(h => !Native.IsWindow(h));
        foreach (var h in _fullFix.Keys.Where(k => !Native.IsWindow(k)).ToList()) _fullFix.Remove(h);
        foreach (var h in _dropTarget.Keys.Where(k => !Native.IsWindow(k)).ToList()) _dropTarget.Remove(h);
        _ruleDone.RemoveWhere(h => !Native.IsWindow(h));
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
        if (_gameHook != IntPtr.Zero) Native.UnhookWinEvent(_gameHook);
        if (_moveHook != IntPtr.Zero) Native.UnhookWinEvent(_moveHook);
        if (_showHook != IntPtr.Zero) Native.UnhookWinEvent(_showHook);
        _dragTimer.Stop();
        _insideTimer.Dispose();
        RestoreEdges(all: true);
        ChromiumFullscreen.ReleaseAll();
        foreach (var (h, s) in _stretched) // beim Beenden nicht zu hoch zurücklassen
            if (Native.IsWindow(h) && !Native.IsIconic(h) && Win.Near(Win.VisibleRect(h), s.set, Tolerance)) Win.SnapTo(h, s.back);
        _preview.Dispose();
        _picker.Dispose();
        _assist.Dispose();
    }
}
