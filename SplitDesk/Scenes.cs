using System.Diagnostics;

namespace SplitDesk;

/// <summary>Gespeicherte Anordnung mehrerer Programme („Streamen“, „Film“ …).</summary>
internal sealed class Scene
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>1–9 = Strg+Alt+F1 … F9, 0 = kein Tastenkürzel.</summary>
    public int Hotkey { get; set; }

    /// <summary>Fenster, die nicht zur Szene gehören, minimieren.</summary>
    public bool MinimizeOthers { get; set; } = true;

    /// <summary>Fenster der Szene, oberstes zuerst.</summary>
    public List<SceneWindow> Windows { get; set; } = new();
}

internal sealed class SceneWindow
{
    /// <summary>Woran das Programm erkannt wird: "exe:discord.exe" oder "aumid:…" (Store-App).</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Womit es gestartet wird (Pfad oder shell:AppsFolder\…).</summary>
    public string Launch { get; set; } = "";

    /// <summary>Starten, wenn es noch nicht läuft.</summary>
    public bool Start { get; set; } = true;

    /// <summary>"Left:Full" … "Right:ColRight" (angedockt), "Free" (freie Lage), "Max" oder "Game" (macht die Spiele-Erkennung).</summary>
    public string Place { get; set; } = "Free";

    /// <summary>Titel beim Speichern – hilft, mehrere Fenster desselben Programms auseinanderzuhalten.</summary>
    public string Title { get; set; } = "";

    /// <summary>Lage als Anteil des Monitors (0–1): X, Y, Breite, Höhe.</summary>
    public double[] Area { get; set; } = new double[4];

    public Rectangle Bounds(Rectangle mon) => Area is not { Length: 4 }
        ? Rectangle.Empty
        : new Rectangle(mon.X + (int)Math.Round(Area[0] * mon.Width), mon.Y + (int)Math.Round(Area[1] * mon.Height),
            (int)Math.Round(Area[2] * mon.Width), (int)Math.Round(Area[3] * mon.Height));

    public static double[] AreaOf(Rectangle r, Rectangle mon) => new[]
    {
        Math.Round((r.X - mon.X) / (double)mon.Width, 5), Math.Round((r.Y - mon.Y) / (double)mon.Height, 5),
        Math.Round(r.Width / (double)mon.Width, 5), Math.Round(r.Height / (double)mon.Height, 5),
    };

    public string PlaceText()
    {
        if (Place == "Game") return L.T("Spiel", "Game");
        if (Place == "Max") return L.T("Maximiert", "Maximized");
        if (AppConfig.ParsePlace(Place) is not { } p) return L.T("Frei", "Free");
        var side = p.left ? L.T("Links", "Left") : L.T("Rechts", "Right");
        return p.kind switch
        {
            SlotKind.ColLeft => side + L.T(" · linke Spalte", " · left column"),
            SlotKind.ColRight => side + L.T(" · rechte Spalte", " · right column"),
            _ => side,
        };
    }
}

/// <summary>Speichert die aktuelle Anordnung als Szene und stellt sie wieder her (startet dabei fehlende Programme).</summary>
internal sealed class SceneManager
{
    private const int StartTimeoutMs = 60_000;

    private readonly Func<AppConfig> _cfg;
    private readonly Func<Layout> _layout;
    private readonly ZoneManager _zones;
    private int _run; // zählt hoch: ein neuer Aufruf bricht den laufenden ab

    /// <summary>Zuletzt angewendete Szene.</summary>
    public string? ActiveId { get; private set; }

    /// <summary>Szene, die gerade hergestellt wird (sonst null), und wie weit sie ist (0–100).</summary>
    public string? RunningId { get; private set; }
    public int Percent { get; private set; }

    /// <summary>Szenen, aktive Szene oder Fortschritt haben sich geändert.</summary>
    public event Action? Changed;

    /// <summary>Für die Anzeige auf dem Bildschirm: Szene, Text, Prozent, fertig?</summary>
    public event Action<Scene, string, int, bool>? Progress;

    public SceneManager(Func<AppConfig> cfg, Func<Layout> layout, ZoneManager zones)
    {
        _cfg = cfg;
        _layout = layout;
        _zones = zones;
    }

    public void NotifyChanged() => Changed?.Invoke();

    public Scene? Find(string idOrName) =>
        _cfg().Scenes.FirstOrDefault(s => s.Id == idOrName)
        ?? _cfg().Scenes.FirstOrDefault(s => s.Name.Equals(idOrName.Trim(), StringComparison.CurrentCultureIgnoreCase));

    // ---------------- Speichern ----------------

    /// <summary>Aktuelle Anordnung unter diesem Namen speichern. Gibt es den Namen schon, wird die Szene aktualisiert.</summary>
    public Scene Save(string name)
    {
        name = name.Trim();
        if (name.Length == 0) name = L.T("Szene", "Scene");
        var scene = _cfg().Scenes.FirstOrDefault(s => s.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (scene == null)
        {
            scene = new Scene { Id = Guid.NewGuid().ToString("N")[..12], Name = name };
            _cfg().Scenes.Add(scene);
        }
        Capture(scene);
        return scene;
    }

    /// <summary>Szene mit der aktuellen Anordnung überschreiben (Name, Tastenkürzel und „starten“ bleiben).</summary>
    public void Capture(Scene scene)
    {
        var mon = _layout().Monitor;
        var list = new List<SceneWindow>();
        foreach (var h in OpenWindows())
        {
            if (Native.IsIconic(h)) continue;
            var app = Identify(h);
            if (app.key.Length == 0) continue;
            var place = _zones.PlaceOf(h);
            var r = AppConfig.ParsePlace(place) is { } p ? _layout().Slot(p.left, p.kind) : Win.Rect(h);
            list.Add(new SceneWindow
            {
                Key = app.key,
                Name = app.name,
                Launch = app.launch,
                Place = place,
                Title = Win.Title(h),
                Area = SceneWindow.AreaOf(r, mon),
                Start = scene.Windows.FirstOrDefault(w => w.Key == app.key)?.Start
                        ?? app.launch.Length > 0 && !NeedsArguments.Contains(app.key),
            });
        }
        scene.Windows = list;
        _cfg().Save();
        ActiveId = scene.Id;
        Log.Write($"Szene „{scene.Name}“ gespeichert: " + string.Join(", ", list.Select(w => $"{w.Key}={w.Place}")));
        Changed?.Invoke();
    }

    /// <summary>Laufen nur mit Parametern sinnvoll (z. B. Minecraft in java) – so nicht startbar.</summary>
    private static readonly HashSet<string> NeedsArguments = new()
    {
        "exe:java.exe", "exe:javaw.exe", "exe:python.exe", "exe:pythonw.exe", "exe:node.exe", "exe:dotnet.exe", "exe:rundll32.exe",
    };

    /// <summary>Melden beim zweiten Start nur „läuft bereits“, statt ihr Fenster aus dem Infobereich zu holen.</summary>
    private static readonly HashSet<string> NoSecondStart = new() { "exe:obs64.exe", "exe:obs32.exe" };

    private List<IntPtr> OpenWindows()
    {
        foreach (var h in _known.Keys.Where(h => !Native.IsWindow(h)).ToList()) _known.Remove(h);
        Win.InvalidateAppWindows();
        return Win.AppWindows().Where(h => Native.IsWindow(h) && !Win.IsOwnProcess(h)).ToList();
    }

    private readonly Dictionary<IntPtr, (string key, string name, string launch)> _known = new();

    private (string key, string name, string launch) Identify(IntPtr h)
    {
        if (_known.TryGetValue(h, out var app)) return app;
        var pid = Win.Pid(h);
        var path = Win.ProcessPath(pid);
        bool frame = path != null && path.EndsWith("applicationframehost.exe", StringComparison.OrdinalIgnoreCase);
        var aumid = frame ? WinShell.GetAumid(h) : path != null && Pins.IsPackagedPath(path) ? Win.ProcessAumid(pid) : null;
        if (aumid != null) app = ("aumid:" + aumid.ToLowerInvariant(), Win.Title(h), "shell:AppsFolder\\" + aumid);
        else if (frame) return ("", "", ""); // Store-App ohne ID: später nochmal versuchen
        else
        {
            var exe = Win.ExeName(h);
            if (exe.Length == 0) return ("", "", "");
            app = ("exe:" + exe, NameOf(path) ?? Path.GetFileNameWithoutExtension(exe), path ?? "");
        }
        _known[h] = app;
        return app;
    }

    private static string? NameOf(string? path)
    {
        if (path == null) return null;
        try
        {
            var d = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            return string.IsNullOrEmpty(d) || d.Length > 40 ? null : d;
        }
        catch { return null; }
    }

    // ---------------- Anwenden ----------------

    public async Task Apply(Scene scene)
    {
        int run = ++_run;
        var sw = Stopwatch.StartNew();
        RunningId = scene.Id;
        ActiveId = scene.Id;
        Percent = 0;
        Log.Write($"Szene „{scene.Name}“ wird hergestellt");

        int total = Math.Max(1, scene.Windows.Count);
        var placed = new Dictionary<SceneWindow, IntPtr>();
        var used = new HashSet<IntPtr>();
        var problems = new List<string>();
        try
        {
            _zones.HoldRules(scene.Windows.Where(w => w.Key.StartsWith("exe:")).Select(w => w.Key[4..]));

            // 1. Offene Fenster den Plätzen zuordnen (gleicher Titel zuerst, dann das oberste)
            var open = OpenWindows();
            foreach (bool sameTitle in new[] { true, false })
                foreach (var w in scene.Windows)
                {
                    if (placed.ContainsKey(w)) continue;
                    var h = open.FirstOrDefault(o => !used.Contains(o) && Identify(o).key == w.Key && (!sameTitle || Win.Title(o) == w.Title));
                    if (h == IntPtr.Zero) continue;
                    placed[w] = h;
                    used.Add(h);
                }

            // 2. Alles andere aus dem Weg
            if (scene.MinimizeOthers)
                foreach (var h in open.Where(h => !used.Contains(h) && !Native.IsIconic(h)))
                    Native.ShowWindowAsync(h, 7 /* SW_SHOWMINNOACTIVE */);

            Report(scene, L.T("Fenster anordnen …", "Arranging windows …"), 0);
            for (int i = scene.Windows.Count - 1; i >= 0; i--) // von hinten nach vorne
                if (placed.TryGetValue(scene.Windows[i], out var h)) Put(scene.Windows[i], h);

            // 3. Fehlende Programme starten
            var waiting = new List<SceneWindow>();
            foreach (var group in scene.Windows.Where(w => !placed.ContainsKey(w)).GroupBy(w => w.Key))
            {
                // Läuft es schon mit weniger Fenstern als gespeichert, bleiben die übrigen Plätze leer
                if (open.Any(o => Identify(o).key == group.Key)) continue;
                var w = group.First();
                if (!w.Start) continue;
                if (NoSecondStart.Contains(w.Key) && IsRunning(w.Key))
                {
                    problems.Add(L.T($"{w.Name} läuft im Infobereich", $"{w.Name} is in the tray"));
                    continue;
                }
                var target = Resolve(w.Launch);
                if (target == null)
                {
                    problems.Add(L.T($"{w.Name} nicht gefunden", $"{w.Name} not found"));
                    continue;
                }
                Log.Write($"Szene: starte {target}");
                Win.Open(target);
                waiting.Add(w);
            }

            // 4. Warten, bis ihre Fenster da sind, und jedes gleich an seinen Platz legen
            int starting = waiting.Count, done = 0;
            int Now() => (int)(100.0 * (total - starting + done) / total);
            if (starting > 0) Report(scene, WaitText(waiting), Now());
            var settle = new List<Task>();
            while (waiting.Count > 0 && sw.ElapsedMilliseconds < StartTimeoutMs)
            {
                await Task.Delay(250);
                if (run != _run) return;
                foreach (var h in OpenWindows())
                {
                    if (used.Contains(h) || Native.IsIconic(h)) continue;
                    var key = Identify(h).key;
                    var w = waiting.FirstOrDefault(x => x.Key == key);
                    if (w == null || !_zones.IsReady(h)) continue;
                    waiting.Remove(w);
                    used.Add(h);
                    placed[w] = h;
                    done++;
                    settle.Add(Settle(w, h, run));
                    Report(scene, waiting.Count > 0 ? WaitText(waiting) : L.T("Fenster anordnen …", "Arranging windows …"), Now());
                }
            }
            foreach (var w in waiting)
                problems.Add(L.T($"{w.Name} hat kein Fenster geöffnet", $"{w.Name} did not open a window"));
            await Task.WhenAll(settle);
            if (run != _run) return;

            // 5. Reihenfolge herstellen. Nach vorne holen nur, wenn es schnell ging – sonst arbeitet man vielleicht schon weiter.
            for (int i = scene.Windows.Count - 1; i >= 0; i--)
                if (placed.TryGetValue(scene.Windows[i], out var h) && Native.IsWindow(h) && starting > 0) _zones.Raise(h);
            if (sw.ElapsedMilliseconds < 8000 && scene.Windows.FirstOrDefault(placed.ContainsKey) is { } top)
                Win.ForceActivate(placed[top]);

            Log.Write($"Szene „{scene.Name}“ fertig nach {sw.ElapsedMilliseconds} ms, {placed.Count}/{scene.Windows.Count} Fenster" +
                      (problems.Count > 0 ? " – " + string.Join(", ", problems) : ""));
            RunningId = null;
            Percent = 100;
            Progress?.Invoke(scene, problems.Count > 0 ? string.Join(" · ", problems) : L.T("Fertig", "Done"), 100, true);
        }
        catch (Exception ex)
        {
            Log.Write($"Szene „{scene.Name}“: {ex}");
            if (run == _run) Progress?.Invoke(scene, L.T("Hat nicht geklappt – siehe Log", "Did not work – see log"), 100, true);
        }
        finally
        {
            if (run == _run)
            {
                RunningId = null;
                _zones.ReleaseRules();
                Changed?.Invoke();
            }
        }
    }

    private static string WaitText(List<SceneWindow> waiting) =>
        L.T("Starte ", "Starting ") + string.Join(", ", waiting.Take(3).Select(w => w.Name)) + " …";

    private void Report(Scene scene, string text, int percent)
    {
        Percent = percent;
        Progress?.Invoke(scene, text, percent, false);
        Changed?.Invoke();
    }

    private void Put(SceneWindow w, IntPtr h)
    {
        if (!_zones.PutAt(h, w.Place, w.Bounds(_layout().Monitor)))
            Log.Write($"Szene: {w.Key} lässt sich nicht verschieben");
    }

    /// <summary>Programme setzen ihre eigene Position oft erst kurz nach dem Öffnen – deshalb nachfassen.</summary>
    private async Task Settle(SceneWindow w, IntPtr h, int run)
    {
        foreach (int ms in new[] { 0, 500, 1200 })
        {
            await Task.Delay(ms);
            if (run != _run || !Native.IsWindow(h)) return;
            if (!Native.IsIconic(h)) Put(w, h);
        }
    }

    private static bool IsRunning(string key)
    {
        var found = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(key[4..]));
        foreach (var p in found) p.Dispose();
        return found.Length > 0;
    }

    /// <summary>
    /// Startziel prüfen. Discord usw. liegen in Ordnern mit Versionsnummer („app-1.0.9187“) – nach deren Update
    /// den neuesten Nachbarordner nehmen. null = nicht zu finden.
    /// </summary>
    internal static string? Resolve(string launch)
    {
        if (launch.Length == 0) return null;
        launch = Pins.MainExe(launch);
        if (launch.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || File.Exists(launch)) return launch;
        try
        {
            var dir = Path.GetDirectoryName(launch);
            var parent = Path.GetDirectoryName(dir);
            if (dir == null || parent == null || !Directory.Exists(parent)) return null;
            var folder = Path.GetFileName(dir);
            int digit = folder.IndexOfAny("0123456789".ToCharArray());
            if (digit < 0) return null;
            return Directory.GetDirectories(parent, folder[..digit] + "*")
                .Select(d => Path.Combine(d, Path.GetFileName(launch)))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }
}
