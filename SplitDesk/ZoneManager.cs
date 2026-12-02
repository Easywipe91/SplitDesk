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
    private readonly IntPtr _hook;
    private readonly IntPtr _moveHook;
    private readonly IntPtr _showHook;

    private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    private const uint EVENT_OBJECT_SHOW = 0x8002;

    // Ziehen zum Andocken
    private readonly System.Windows.Forms.Timer _dragTimer = new() { Interval = 30 };
    private readonly SnapPreview _preview = new();
    private IntPtr _dragWin;
    private Rectangle? _dragTarget;
    private readonly Dictionary<IntPtr, (Rectangle zone, DateTime at)> _dropTarget = new();

    // Programm-Regeln (immer auf einer Hälfte öffnen)
    private readonly HashSet<IntPtr> _ruleDone = new();

    // Layout-Schnappschuss (Standby / Monitor-Aus)
    private Dictionary<IntPtr, Rectangle> _snapshot = new();

    private readonly HashSet<IntPtr> _zoomed = new();
    private readonly Dictionary<IntPtr, bool> _lastSide = new();       // zuletzt links (true) / rechts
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
        _hook = Native.SetWinEventHook(Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero, _locDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        _moveDelegate = OnMoveSize;
        _moveHook = Native.SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero, _moveDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        _showDelegate = OnShow;
        _showHook = Native.SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW,
            IntPtr.Zero, _showDelegate, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        _dragTimer.Tick += (_, _) => OnDragTick();
    }

    private void OnLocationChange(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != Native.OBJID_WINDOW || idChild != 0 || h == IntPtr.Zero) return;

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
        bool coversMonitor = r.Contains(lay.Monitor) && (noCaption || !Native.IsZoomed(h));
        if (!coversMonitor)
        {
            // Normale Lage merken, damit wir später wissen, auf welche Hälfte das Vollbild gehört
            if (r.Width > 0 && r.Width < lay.Monitor.Width)
                _lastSide[h] = Win.Center(r).X < lay.SplitX;
            if (!_fullFix.ContainsKey(h) && _halfFull.TryGetValue(h, out var side) && r != (side ? lay.LeftZone : lay.RightZone))
                _halfFull.Remove(h); // Vollbild verlassen
            return false;
        }

        if (!_cfg().HalfFullscreen) return false;
        if (Win.IsOwnProcess(h) || Win.IsShellWindow(h) || (Win.ExStyle(h) & Native.WS_EX_TOOLWINDOW) != 0) return false;
        if (IsOverlay(h)) return false;
        if (_cfg().IsIgnored(Win.ExeName(h))) return false;
        if (_halfFull.ContainsKey(h) && _fullFix.ContainsKey(h)) return true; // Nachkorrektur läuft schon

        bool left = _lastSide.TryGetValue(h, out var l) ? l : Cursor.Position.X < lay.SplitX;
        Log.Write($"Vollbild auf Hälfte: {Win.ExeName(h)} {Win.ClassName(h)} zoomed={Native.IsZoomed(h)} → {(left ? "links" : "rechts")}");
        _halfFull[h] = left;
        _fullFix[h] = DateTime.UtcNow;
        _ = KeepOnHalf(h, left);
        return true;
    }

    /// <summary>
    /// Browser stellen ihr Vollbild nach dem ersten Verkleinern oft noch einmal auf den ganzen Monitor
    /// (Übergangsanimation). Deshalb ~2 s lang immer wieder auf die Hälfte legen, bis es liegen bleibt.
    /// </summary>
    private async Task KeepOnHalf(IntPtr h, bool left)
    {
        try
        {
            _games.MarkFullscreen(h); // Windows-Taskleiste legt sich dahinter
            int stable = 0;
            for (int i = 0; i < 40 && stable < 6; i++)
            {
                if (!Native.IsWindow(h) || !_halfFull.ContainsKey(h)) return;
                var lay = _layout();
                var zone = left ? lay.LeftZone : lay.RightZone;
                var r = Win.Rect(h);
                if (r == zone)
                {
                    stable++;
                }
                else if (r.Contains(lay.Monitor) || r.Width > zone.Width)
                {
                    stable = 0;
                    Native.SetWindowPos(h, IntPtr.Zero, zone.X, zone.Y, zone.Width, zone.Height,
                        Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_FRAMECHANGED);
                }
                else
                {
                    _halfFull.Remove(h); // Vollbild wurde verlassen
                    return;
                }
                await Task.Delay(50);
            }
            if (stable < 6) Log.Write($"Vollbild: {Win.ExeName(h)} wehrt sich gegen die Hälfte");
        }
        finally
        {
            _fullFix.Remove(h);
        }
    }

    private static readonly HashSet<string> OverlayExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "gamebar.exe", "gamebarftserver.exe", "searchhost.exe", "startmenuexperiencehost.exe",
        "shellexperiencehost.exe", "textinputhost.exe", "lockapp.exe",
    };

    /// <summary>
    /// Overlays (Xbox Game Bar, Windows-Oberflächen, durchklickbare Einblendungen) decken den Monitor
    /// absichtlich ab – die dürfen nicht auf eine Hälfte verkleinert werden.
    /// </summary>
    private static bool IsOverlay(IntPtr h)
    {
        if (Win.IsCloaked(h)) return true;
        var cls = Win.ClassName(h);
        if (cls is "Windows.UI.Core.CoreWindow" or "ApplicationFrameWindow") return true;
        long ex = Win.ExStyle(h);
        if ((ex & 0x20 /* WS_EX_TRANSPARENT */) != 0) return true;
        return OverlayExes.Contains(Win.ExeName(h));
    }

    /// <summary>Fenster ist gerade "Vollbild auf einer Hälfte" (Leiste dort soll dahinter).</summary>
    public bool IsHalfFullscreen(IntPtr h)
    {
        if (!_halfFull.TryGetValue(h, out var left)) return false;
        var lay = _layout();
        return Win.Rect(h) == (left ? lay.LeftZone : lay.RightZone);
    }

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
                return;
            }

            // Direkt nach dem Ziehen an den oberen Rand gilt die Hälfte unter der Maus
            var target = _dropTarget.TryGetValue(h, out var drop) && (DateTime.UtcNow - drop.at).TotalSeconds < 2
                ? drop.zone
                : _layout().WorkFor(Win.Center(normal));
            Dock(h, target, normal);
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

    /// <summary>
    /// Win+← / Win+→: auf die Hälfte · Win+↑: auf der aktuellen Hälfte maximieren ·
    /// Win+↓: angedockt → ursprüngliche Größe, sonst minimieren.
    /// </summary>
    public void HandleWinArrow(Keys key)
    {
        var h = ForegroundCandidate();
        if (h == IntPtr.Zero) return;
        var lay = _layout();
        bool onLeft = Win.Center(Win.VisibleRect(h)).X < lay.SplitX;
        switch (key)
        {
            case Keys.Left:
                DockWindow(h, true);
                break;
            case Keys.Right:
                DockWindow(h, false);
                break;
            case Keys.Up:
                if (!IsDocked(h)) DockWindow(h, onLeft);
                break;
            case Keys.Down:
                if (IsDocked(h) && _original.TryGetValue(h, out var orig)) Undock(h, orig);
                else Native.ShowWindow(h, Native.SW_MINIMIZE);
                break;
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
        Rectangle? target = lay.Monitor.Contains(p) && p.Y <= lay.Monitor.Top + 8 ? lay.WorkFor(p) : null;
        if (target == _dragTarget) return;
        _dragTarget = target;
        if (target is { } t) _preview.ShowAt(t, _dragWin);
        else _preview.HideNow();
    }

    private void StopDrag()
    {
        _dragTimer.Stop();
        _preview.HideNow();
        _dragWin = IntPtr.Zero;
        _dragTarget = null;
    }

    private void EndDrag(IntPtr h)
    {
        var target = _dragTarget;
        StopDrag();
        if (target is { } zone)
        {
            _dropTarget[h] = (zone, DateTime.UtcNow);
            _ = DockAfterDrop(h, zone);
        }
        else
        {
            _ = CorrectWindowsSnap(h);
        }
    }

    private async Task DockAfterDrop(IntPtr h, Rectangle zone)
    {
        await Task.Delay(80); // Windows' eigenes Einrasten (oben = maximieren) erst abschließen lassen
        if (!Native.IsWindow(h) || _busy.Contains(h)) return;
        if (Native.IsZoomed(h)) return; // Maximieren-Abfang übernimmt mit dem gemerkten Ziel
        Dock(h, zone);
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

    // ---------------- Programme immer auf einer Hälfte ----------------

    private void OnShow(IntPtr hook, uint ev, IntPtr h, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != Native.OBJID_WINDOW || idChild != 0 || h == IntPtr.Zero) return;
        if (_cfg().AppRules.Count == 0 || _ruleDone.Contains(h)) return;
        if (Native.GetAncestor(h, Native.GA_ROOT) != h) return;
        if (_cfg().FindRule(Win.ExeName(h)) == null) return;
        _ = ApplyRuleSoon(h);
    }

    private async Task ApplyRuleSoon(IntPtr h)
    {
        // Programme setzen ihre gespeicherte Position oft erst kurz nach dem Anzeigen
        foreach (int delay in new[] { 400, 1100 })
        {
            await Task.Delay(delay);
            if (!Native.IsWindow(h)) return;
            var rule = _cfg().FindRule(Win.ExeName(h));
            if (rule == null || !Win.IsAppWindow(h) || !IsEligible(h)) continue;
            var zone = _layout().WorkFor(rule.OnLeft);
            if (IsDocked(h) && _zoneOf.TryGetValue(h, out var z) && z == zone) continue;
            if (Native.IsIconic(h)) continue;
            Dock(h, zone);
            _ruleDone.Add(h);
        }
    }

    /// <summary>
    /// Regeln auf bereits offene Fenster anwenden (beim Start bzw. wenn eine Regel neu/geändert ist).
    /// </summary>
    public void ApplyRules(string? onlyExe = null)
    {
        var cfg = _cfg();
        if (cfg.AppRules.Count == 0) return;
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
            var rule = cfg.FindRule(exe);
            if (rule == null || !IsEligible(h)) continue;
            Dock(h, _layout().WorkFor(rule.OnLeft));
            _ruleDone.Add(h);
        }
    }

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

        SetNormal(h, target);
        Win.SnapTo(h, target); // unsichtbare Ränder ausgleichen
        _zoneOf[h] = target;
    }

    private void Undock(IntPtr h, Rectangle original)
    {
        _zoneOf.Remove(h);
        _original.Remove(h);
        SetNormal(h, original);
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
    }

    public void ToggleForeground()
    {
        var h = ForegroundCandidate();
        if (h == IntPtr.Zero) return;
        if (IsDocked(h) && _original.TryGetValue(h, out var orig))
            Undock(h, orig);
        else
            Dock(h, _layout().WorkFor(Win.Center(Win.VisibleRect(h))));
    }

    public void RestoreForeground()
    {
        var h = ForegroundCandidate();
        if (h != IntPtr.Zero && _original.TryGetValue(h, out var orig))
            Undock(h, orig);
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
            Dock(h, lay.WorkFor(Win.Center(zone)));
        }
    }

    public void Prune()
    {
        foreach (var h in _zoneOf.Keys.Where(k => !Native.IsWindow(k)).ToList())
        {
            _zoneOf.Remove(h);
            _original.Remove(h);
        }
        _zoomed.RemoveWhere(h => !Native.IsWindow(h));
        foreach (var h in _lastSide.Keys.Where(k => !Native.IsWindow(k)).ToList()) _lastSide.Remove(h);
        foreach (var h in _halfFull.Keys.Where(k => !Native.IsWindow(k)).ToList()) _halfFull.Remove(h);
        foreach (var h in _fullFix.Keys.Where(k => !Native.IsWindow(k)).ToList()) _fullFix.Remove(h);
        foreach (var h in _dropTarget.Keys.Where(k => !Native.IsWindow(k)).ToList()) _dropTarget.Remove(h);
        _ruleDone.RemoveWhere(h => !Native.IsWindow(h));
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
        if (_moveHook != IntPtr.Zero) Native.UnhookWinEvent(_moveHook);
        if (_showHook != IntPtr.Zero) Native.UnhookWinEvent(_showHook);
        _dragTimer.Stop();
        _preview.Dispose();
    }
}
