using System.IO;
using System.Net.Http;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// Automatischer Test der fertigen SplitDesk.exe auf einem echten Windows (läuft auf dem Build-Server vor jedem Release).
// Aufruf: SmokeTest <SplitDesk.exe> <Ordner für Screenshots>. Rückgabe 0 = alles gut.
// Achtung: setzt die SplitDesk-Einstellungen zurück – nicht auf dem eigenen PC ausführen.

internal static class SmokeTest
{
    private static string _exe = "", _shots = "";
    private static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SplitDesk");
    private static readonly List<string> Failed = new();
    private static int _shotNo;
    private static int W, H;
    private const int BarH = 48;

    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        if (Path.GetFileName(Environment.ProcessPath) == "testapp.exe") { Application.Run(new TestWindow(false, name: "Zweitprogramm")); return 0; } // startet ohne Parameter
        if (args.Contains("--window")) { Application.Run(new TestWindow(false)); return 0; }
        if (Path.GetFileName(Environment.ProcessPath) == "demo.exe") { Application.Run(new TestWindow(false, name: "Demo gestartet")); return 0; }
        if (args.Contains("--jump")) { File.WriteAllText(JumpMarker, "ok"); return 0; } // Aufgabe aus der Sprungliste
        if (args.Contains("--media")) { Application.Run(new MediaWindow()); return 0; }
        if (args.Contains("--drop")) { Application.Run(new DropWindow()); return 0; }
        if (args.Contains("--source")) { Application.Run(new SourceWindow()); return 0; }
        if (args.Contains("--other")) { Application.Run(new TestWindow(false, name: "Drittfenster")); return 0; }
        if (args.Contains("--video")) { Application.Run(new TestWindow(false, video: true)); return 0; }
        if (args.Contains("--game")) { Application.Run(new TestWindow(true)); return 0; }
        if (Environment.GetEnvironmentVariable("CI") != "true") { Console.WriteLine("Nur für den Build-Server."); return 2; }

        _exe = Path.GetFullPath(args[0]);
        _shots = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(_shots);
        Environment.SetEnvironmentVariable("SPLITDESK_TEST", "1");
        Environment.SetEnvironmentVariable("SPLITDESK_LANG", "de"); // Beschriftungen auf Deutsch prüfen (länger als Englisch)

        Microsoft.Win32.Registry.SetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0);
        U.SetResolution(1920, 1080);
        Thread.Sleep(2000);
        var b = Screen.PrimaryScreen!.Bounds;
        W = b.Width; H = b.Height;
        Console.WriteLine($"Bildschirm {W}×{H}, Skalierung {U.GetDpiForSystem() * 100 / 96} %");

        foreach (var (name, test) in new (string, Action)[]
                 {
                     ("Start", Start), ("Fenster", Windows), ("Szenen", Scenes), ("Stream Deck", StreamDeck), ("Spiel und Maus", Game), ("Video", Video), ("Browser", Browsers), ("Chromium", Chromium), ("Videoplayer", Players), ("Ränder", Edges), ("Vorschau", Previews), ("Hilfsprogramm", HelperPin), ("Sprungliste", JumpList), ("Menüs", Menus), ("Akku", Battery),
                     ("Zweiter Start", SecondStart), ("Absturzwächter", Watchdog), ("Beenden", Quit),
                     ("Update", Update), ("Update mit falscher Prüfsumme", BadUpdate), ("Rückfall", Rollback),
                 })
        {
            if (Environment.GetEnvironmentVariable("SMOKE_ONLY") is { Length: > 0 } only && !only.Split(',').Contains(name)) continue;
            Console.WriteLine($"== {name}");
            try { test(); }
            catch (Exception ex) { Check($"{name}: {ex.GetType().Name} {ex.Message}", false); }
        }

        var log = LogText();
        var bad = log.Split('\n').Where(l => Regex.IsMatch(l, @"Absturz:|Fehler \(UI\)|Fehler beim Start| zeichnen: |  Takt: |RefreshWindows: |Tastatur-Hook: ")).Take(5).ToList();
        Check("Keine Fehler im Log" + string.Concat(bad.Select(l => "\n        " + l.Trim())), bad.Count == 0);
        if (Environment.GetEnvironmentVariable("SMOKE_ONLY") is { Length: > 0 }) Console.WriteLine(string.Join("\n", log.Split('\n').Where(l => l.Contains("TEST Größe") || l.Contains("TEST Besitzer") || l.Contains("TEST Hilfs")).Take(60)));
        KillAll();
        File.WriteAllText(Path.Combine(_shots, "log.txt"), log);
        if (Failed.Count > 0) Console.WriteLine("--- Log\n" + string.Join('\n', log.Split('\n').Where(l => !l.Contains("TEST bar"))));

        Console.WriteLine(Failed.Count == 0 ? "\nALLES GUT" : $"\n{Failed.Count} FEHLER:\n  " + string.Join("\n  ", Failed));
        return Failed.Count == 0 ? 0 : 1;
    }

    // ---------------- Tests ----------------

    private const string Config = """
        {"ConfigVersion":3,"HideWindowsTaskbar":true,"AutoUpdate":AUTO,"ClipCursorInGames":true,
         "Games":["testgame.exe"],"GameSide":"Left","ShowSysStats":true,"OwnStartMenu":true}
        """;

    private static void Reset(bool autoUpdate = false)
    {
        KillAll();
        if (Directory.Exists(Data))
            foreach (var f in Directory.GetFiles(Data).Where(f => !f.EndsWith("log.txt"))) File.Delete(f);
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "config.json"), Config.Replace("AUTO", autoUpdate ? "true" : "false"));
    }

    private static void Start()
    {
        KillAll();
        if (Directory.Exists(Data)) Directory.Delete(Data, true);
        Reset();
        Launch(_exe, "--background");
        Check("Beide Leisten sichtbar", Until(BarsVisible, 20));
        Check("Windows-Taskleiste ausgeblendet", Until(() => !ExplorerBarVisible(), 5));
        Thread.Sleep(1500);
        Shot("start");
    }

    private static void Windows()
    {
        var h = OpenWindow("--window", "SmokeTest.exe", "Testfenster");
        var left = new Rectangle(0, 0, W / 2, H - BarH);
        var right = new Rectangle(W / 2, 0, W / 2, H - BarH);

        U.Keys(0x11, 0x12, 0x27);
        Check("Strg+Alt+Rechts: rechte Hälfte", Until(() => Near(U.Visible(h), right), 4), U.Visible(h));
        U.Keys(0x11, 0x12, 0x25);
        Check("Strg+Alt+Links: linke Hälfte", Until(() => Near(U.Visible(h), left), 4), U.Visible(h));
        Shot("angedockt");

        U.Keys(0x5B, 0x25);
        Check("Win+Links: linke Spalte", Until(() => Near(U.Visible(h), left with { Width = W / 4 }), 4), U.Visible(h));
        Check("Fensterauswahl für die freie Seite öffnet", Until(() => Popup(300, 500) != IntPtr.Zero, 4));
        Thread.Sleep(500);
        Shot("spalte");
        U.Keys(0x1B);
        Check("Esc schließt die Fensterauswahl", Until(() => Popup(300, 500) == IntPtr.Zero, 3));

        // … und sie bleibt nicht stehen, wenn ein anderes Fenster nach vorne kommt
        Focus(h);
        U.Keys(0x11, 0x12, 0x25);
        Thread.Sleep(500);
        U.Keys(0x5B, 0x25);
        Until(() => Popup(300, 500) != IntPtr.Zero, 4);
        Thread.Sleep(300);
        U.SetForegroundWindow(h);
        Check("Fensterauswahl verschwindet bei Fensterwechsel", Until(() => Popup(300, 500) == IntPtr.Zero, 3));
        Focus(h);

        U.ShowWindow(h, 9);
        U.SetWindowPos(h, IntPtr.Zero, W / 2 + 200, 150, 500, 400, 0x4);
        Thread.Sleep(600);
        U.ShowWindow(h, 3);
        Check("Maximieren füllt nur die rechte Hälfte", Until(() => Near(U.Visible(h), right), 4), U.Visible(h));
    }

    private static void Game()
    {
        var zone = new Rectangle(0, 0, W / 2, H);
        U.SetCursorPos(W / 4, H / 2);
        var h = OpenWindow("--game", "testgame.exe", "Testspiel");
        Check("Spiel randlos auf der linken Hälfte", Until(() => U.Rect(h) == zone, 6), U.Rect(h));
        U.SetCursorPos(W / 4, H / 2);
        Check("Maus im Spiel gefangen", Until(() => U.Foreground() == h && zone.Contains(U.Clip()) && U.Clip().Width <= W / 2, 6), U.Clip());
        Shot("spiel");

        for (int i = 1; i <= 5; i++)
        {
            // Das Testspiel fängt die Maus selbst ständig neu ein, solange es vorne ist – wie manche echten Spiele
            var sw = Stopwatch.StartNew();
            U.Keys(0x5B);
            bool free = Until(() => U.Clip().Width >= W, 3, 2);
            long ms = sw.ElapsedMilliseconds;
            Check($"Win-Taste {i}: Maus frei nach {ms} ms", free && ms < 150);
            Check("  Startmenü offen", Until(() => Popup(400, 500) != IntPtr.Zero, 4));
            U.SetCursorPos(W * 3 / 4, H / 2);
            Thread.Sleep(900);
            Check("  Maus bleibt auf der anderen Hälfte", U.Cursor().X > W / 2 && U.Clip().Width >= W, U.Clip());
            if (i == 1) Shot("maus_frei");
            U.SetCursorPos(W / 4, 60);
            U.Click();
            Check("  Zurück im Spiel: wieder gefangen", Until(() => U.Foreground() == h && U.Clip().Width <= W / 2, 5), U.Clip());
            Thread.Sleep(1600);
        }
        Kill("testgame");
        Check("Spiel zu: Maus frei", Until(() => U.Clip().Width >= W, 4), U.Clip());
    }

    private static void Video()
    {
        // Alles andere weg, sonst ist die andere Hälfte nicht leer
        KillWindows();
        var minimized = MinimizeAll();
        var left = new Rectangle(0, 0, W / 2, H);
        U.SetCursorPos(W / 4, H / 2);
        var v = OpenWindow("--video", "testvideo.exe", "Testvideo");
        U.SetCursorPos(W / 4, H / 2);
        Check("Vollbild bleibt auf der linken Hälfte", Until(() => left.Contains(U.Rect(v)) && U.Rect(v).Width == W / 2, 6), U.Rect(v));
        Check("Leere Hälfte wird schwarz (samt Leiste)", Until(RightBlack, 6));
        Check("  Volle Höhe, Leiste dahinter", U.Rect(v).Height == H && Until(() => SameAsVideo(), 3), U.Rect(v));
        Check("  Video bleibt sichtbar", !IsBlack(W / 4, H / 3) && U.Foreground() == v);
        Thread.Sleep(300);
        Shot("video_schwarz");

        U.SetCursorPos(W * 3 / 4, H / 2);
        Check("Maus dorthin bewegen: sofort wieder da", Until(() => !RightBlack(), 1));
        U.SetCursorPos(W / 4, H / 2);
        Check("Maus zurück: wieder schwarz", Until(RightBlack, 5));
        U.Keys(0x5B);
        Check("Win-Taste: Leiste kommt vor", Until(() => !SameAsVideo(), 3));
        Thread.Sleep(1000);
        Shot("video_startmenue");
        U.Keys(0x1B);
        Thread.Sleep(500);
        Focus(v);
        U.SetCursorPos(W / 4, H / 2);
        Check("  danach wieder dahinter", Until(SameAsVideo, 4));
        Check("  und wieder schwarz", Until(RightBlack, 6));

        var t = OpenWindow("--window", "SmokeTest.exe", "Testfenster");
        U.SetWindowPos(t, IntPtr.Zero, W / 2 + 200, 150, 500, 400, 0x14);
        U.SetCursorPos(W / 4, H / 2);
        Check("Fenster auf der anderen Hälfte: nicht schwarz", Until(() => !RightBlack(), 2));
        Focus(v);
        U.SetCursorPos(W / 4, H / 2);
        Thread.Sleep(5000);
        Check("  bleibt so, auch wenn das Video vorne ist", !RightBlack() && !IsBlack(W / 2 + 400, 300));
        Focus(t);
        Thread.Sleep(2500);
        Check("  nebenan arbeiten: Leiste bleibt hinter dem Video", SameAsVideo());
        Shot("video_mit_fenster");
        U.ShowWindow(t, 6);
        Focus(v);
        U.SetCursorPos(W / 4, H / 2);
        Check("Fenster minimiert: wieder schwarz", Until(RightBlack, 6));

        U.PostMessage(v, 0x8001, IntPtr.Zero, IntPtr.Zero); // Vollbild verlassen, Fenster bleibt gleich groß
        Check("Vollbild verlassen: nicht mehr schwarz", Until(() => !RightBlack(), 3));
        U.SetCursorPos(W / 4, H / 2);
        Thread.Sleep(4000);
        Check("  Fenster mit Titelleiste: bleibt sichtbar", !RightBlack());
        Check("  Leiste wieder vorne", !SameAsVideo());
        U.PostMessage(v, 0x8002, IntPtr.Zero, IntPtr.Zero);
        Check("Wieder Vollbild: wieder schwarz", Until(RightBlack, 8));

        Kill("testvideo");
        Check("Video zu: Hälfte wieder da", Until(() => !RightBlack(), 3));
        KillWindows();
        foreach (var w in minimized) U.ShowWindow(w, 9);
        Thread.Sleep(500);
        OpenWindow("--window", "SmokeTest.exe", "Testfenster"); // für die folgenden Tests
    }

    private static List<IntPtr> MinimizeAll()
    {
        var own = Mains().Select(p => p.Id).ToHashSet();
        var minimized = new List<IntPtr>();
        foreach (var w in U.TopWindows())
            if (U.IsWindowVisible(w) && U.Title(w).Length > 0 && !own.Contains(U.Pid(w)) && U.ClassName(w) is not ("Progman" or "WorkerW" or "Shell_TrayWnd"))
            {
                U.ShowWindow(w, 6);
                minimized.Add(w);
            }
        return minimized;
    }

    /// <summary>Vollbild in echten Browsern (Firefox so eingestellt, wie es die Anleitung empfiehlt).</summary>
    private static void Browsers()
    {
        KillWindows();
        var minimized = MinimizeAll();
        var dir = Path.Combine(Path.GetTempPath(), "sd-browser");
        Directory.CreateDirectory(dir);
        var page = Path.Combine(dir, "test.html");
        File.WriteAllText(page, "<title>Browsertest</title><body style='margin:0;background:#cc0' onkeydown='if(event.key==\"f\")document.fullscreenElement?document.exitFullscreen():d.requestFullscreen()'>" +
                                "<div id=d style='width:100%;height:80vh;background:#0a0'>Video</div>");
        var url = new Uri(page).AbsoluteUri;
        var dock = new Rectangle(0, 0, W / 2, H - BarH);

        foreach (var (name, exe) in new[]
                 {
                     ("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
                     ("firefox", @"C:\Program Files\Mozilla Firefox\firefox.exe"),
                 })
        {
            if (!File.Exists(exe)) { Console.WriteLine($"  --     {name} ist nicht installiert"); continue; }
            var prof = Path.Combine(dir, name + Environment.TickCount64);
            Directory.CreateDirectory(prof);
            if (name == "firefox")
            {
                File.WriteAllText(Path.Combine(prof, "user.js"), """
                    user_pref("full-screen-api.ignore-widgets", true);
                    user_pref("browser.aboutwelcome.enabled", false);
                    user_pref("datareporting.policy.dataSubmissionPolicyBypassNotification", true);
                    user_pref("browser.shell.checkDefaultBrowser", false);
                    user_pref("termsofuse.bypassNotification", true);
                    user_pref("browser.startup.homepage_override.mstone", "ignore");
                    """);
                Launch(exe, $"-no-remote -profile \"{prof}\" -new-window {url}");
            }
            else Launch(exe, $"--user-data-dir=\"{prof}\" --no-first-run --no-default-browser-check --new-window {url}");

            IntPtr h = IntPtr.Zero;
            Check($"{name} öffnet", Until(() => (h = U.TopWindows().FirstOrDefault(w => U.IsWindowVisible(w) && U.Title(w).StartsWith("Browsertest"))) != IntPtr.Zero, 40, 250));
            if (h == IntPtr.Zero) continue;
            Thread.Sleep(3000);
            Focus(h);
            U.Keys(0x11, 0x12, 0x25);
            Check($"  {name} angedockt", Until(() => Near(U.Visible(h), dock), 5), U.Visible(h));
            Thread.Sleep(3000);
            Check("  Video im Fenster: nicht schwarz", !RightBlack());

            U.SetCursorPos(W / 4, H / 2);
            U.Click(); // Seite aktiv
            for (int i = 1; i <= 2; i++)
            {
                U.SetCursorPos(W / 4, H / 2);
                U.Keys(0x46);
                Check($"  Vollbild {i}: andere Hälfte schwarz", Until(RightBlack, 10));
                Check("  Video bleibt auf seiner Hälfte", U.Visible(h).Right <= W / 2 + 1 && IsGreen(W / 4, 40), U.Visible(h));
                Check("  Kein Streifen am Rand", IsGreen(0, H / 3) && IsGreen(W / 2 - 1, H / 3) && IsGreen(W / 4, 0) && IsGreen(W / 4, H - 1),
                    $"{Pixel(0, H / 3)} {Pixel(W / 2 - 1, H / 3)} {Pixel(W / 4, 0)} {Pixel(W / 4, H - 1)}");
                Check("  Volle Höhe, Leiste dahinter", Until(() => IsGreen(W / 4, H - 6) && IsGreen(60, H - 6), 3), U.Visible(h));
                Shot($"{name}_vollbild{i}");
                U.Keys(0x46);
                Check($"  Vollbild {i} beendet: nicht mehr schwarz", Until(() => !RightBlack(), 4));
                Thread.Sleep(4000);
                Check("  bleibt so", !RightBlack());
                Check("  Fenster sitzt wieder genau", Near2(U.Visible(h), dock), U.Visible(h));
                Check("  Leiste wieder da", !IsGreen(W / 4, H - 6) && !IsGreen(60, H - 6));
            }
            Shot($"{name}_danach");
            Kill(name);
            Thread.Sleep(1500);
        }
        foreach (var w in minimized) U.ShowWindow(w, 9);
        Thread.Sleep(500);
        OpenWindow("--window", "SmokeTest.exe", "Testfenster"); // für die folgenden Tests
    }

    /// <summary>
    /// Edge und Chrome mit der Maus bedienen: Vollbild per Knopf und per Doppelklick, im Vollbild klicken (Pause).
    /// Chromium setzt dabei von sich aus immer wieder die volle Monitorgröße.
    /// </summary>
    private static void Chromium()
    {
        KillWindows();
        var minimized = MinimizeAll();
        var dir = Path.Combine(Path.GetTempPath(), "sd-chromium");
        Directory.CreateDirectory(dir);
        var page = Path.Combine(dir, "test.html");
        File.WriteAllText(page, """
            <title>Chromiumtest 0</title>
            <style>body{margin:0;background:#cc0}#d{width:100%;height:92vh;background:#0a0;position:relative}#d:fullscreen{height:100%}
            #b{position:absolute;left:0;right:0;bottom:0;height:30%;background:#0a0;border:0;font-size:30px}</style>
            <div id=d>Video<button id=b>Vollbild</button></div>
            <script>
            let n = 0; const full = () => document.fullscreenElement ? document.exitFullscreen() : d.requestFullscreen();
            b.onclick = e => { e.stopPropagation(); full(); };
            b.ondblclick = e => e.stopPropagation();
            d.onclick = () => document.title = 'Chromiumtest ' + ++n;
            d.ondblclick = full;
            </script>
            """);
        var url = new Uri(page).AbsoluteUri;
        var dock = new Rectangle(0, 0, W / 2, H - BarH);
        var half = new Rectangle(0, 0, W / 2, H);
        foreach (var (name, exe) in new[]
                 {
                     ("msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"),
                     ("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
                 })
        {
            if (!File.Exists(exe)) { Console.WriteLine($"  --     {name} ist nicht installiert"); continue; }
            Kill(name);
            var prof = Path.Combine(dir, name + Environment.TickCount64);
            Launch(exe, $"--user-data-dir=\"{prof}\" --no-first-run --no-default-browser-check --new-window {url}");
            IntPtr h = IntPtr.Zero;
            Check($"{name} öffnet", Until(() => (h = U.TopWindows().FirstOrDefault(w => U.IsWindowVisible(w) && U.Title(w).StartsWith("Chromiumtest"))) != IntPtr.Zero, 40, 250));
            if (h == IntPtr.Zero) continue;
            Thread.Sleep(3000);
            Focus(h);
            U.Keys(0x11, 0x12, 0x25);
            Check($"  {name} angedockt", Until(() => Near(U.Visible(h), dock), 5), U.Visible(h));
            Thread.Sleep(2000);
            Shot($"{name}_fenster");

            var video = new Point(W / 4, H * 45 / 100);
            var button = new Point(W / 4, H * 78 / 100);
            bool jumped = false; // war das Fenster zwischendurch auf Monitorbreite?
            void Step(string what, Action act, int ms = 4000)
            {
                var trace = new List<string>();
                var sw = Stopwatch.StartNew();
                string last = "";
                jumped = false;
                var acting = Task.Run(act);
                while (sw.ElapsedMilliseconds < ms || !acting.IsCompleted)
                {
                    var now = $"{U.Rect(h)} vorne={U.Foreground() == h}";
                    jumped |= U.Rect(h).Width == W;
                    if (now != last) trace.Add($"{sw.ElapsedMilliseconds} {last = now}");
                    Thread.Sleep(1);
                }
                Console.WriteLine($"         {what}: {string.Join(" | ", trace.Take(14))}{(trace.Count > 14 ? $" … {trace.Count} Wechsel, zuletzt {trace[^1]}" : "")}");
            }
            void Double() { U.SetCursorPos(video); U.Click(); U.Click(); }

            for (int i = 1; i <= 2; i++)
            {
                int other0 = W / 2; // die jeweils andere Hälfte
                if (i == 2) // zweiter Durchgang auf der rechten Hälfte
                {
                    dock.X = half.X = W / 2;
                    video.X += W / 2;
                    button.X += W / 2;
                    other0 = 0;
                    Focus(h);
                    U.Keys(0x11, 0x12, 0x27);
                    Check($"  {name} rechts angedockt", Until(() => Near(U.Visible(h), dock), 5), U.Visible(h));
                    Thread.Sleep(1500);
                }
                Step("Knopf", () => { U.SetCursorPos(button); U.Click(); });
                Check($"  {name} Knopf {i}: bleibt auf der Hälfte", U.Rect(h) == half, U.Rect(h));
                Shot($"{name}_knopf{i}");
                for (int k = 1; k <= 3; k++)
                {
                    var title = U.Title(h);
                    Step($"Klick {k}", () => { U.SetCursorPos(video); U.Click(); }, 2000);
                    Check($"  Klick {k} (Pause): bleibt auf der Hälfte", U.Rect(h) == half && U.Title(h) != title, U.Rect(h));
                    Check($"  Klick {k}: kein Aufblitzen", !jumped);
                    Check("  Symbol bleibt in der Leiste", LastBar().Contains($"g:{name}.exe="), LastBar());
                }
                var other = OpenWindow("--window", "SmokeTest.exe", "Testfenster");
                U.SetWindowPos(other, IntPtr.Zero, other0 + 100, 150, 600, 400, 0x14);
                Step("Andere Hälfte benutzen", () => { U.SetCursorPos(other0 + 300, 350); U.Click(); }, 3000);
                Check("  Auf der anderen Hälfte arbeiten: Video bleibt", U.Rect(h) == half && U.Foreground() == other, U.Rect(h));
                Step("Zurück ins Video", () => { U.SetCursorPos(video); U.Click(); }, 3000);
                Check("  Zurück ins Video klicken: bleibt", U.Rect(h) == half && U.Foreground() == h, U.Rect(h));
                Kill("testapp2");
                U.PostMessage(other, 0x10, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(500);
                Focus(h);
                Step("Knopf aus", () => { U.SetCursorPos(button); U.Click(); });
                Check("  Fenster sitzt wieder genau", Near2(U.Visible(h), dock), U.Visible(h));

                Step("Doppelklick", Double);
                Check($"  {name} Doppelklick {i}: bleibt auf der Hälfte", U.Rect(h) == half, U.Rect(h));
                Step("Klick", () => { U.SetCursorPos(video); U.Click(); }, 2000);
                Check("  Klick (Pause): bleibt auf der Hälfte", U.Rect(h) == half, U.Rect(h));
                Check("  Klick: kein Aufblitzen", !jumped);
                Step("Doppelklick aus", Double);
                Check("  Fenster sitzt wieder genau", Near2(U.Visible(h), dock), U.Visible(h));
            }
            dock.X = half.X = 0;
            Kill(name);
            Thread.Sleep(1500);
        }
        foreach (var w in minimized) U.ShowWindow(w, 9);
        Thread.Sleep(500);
        OpenWindow("--window", "SmokeTest.exe", "Testfenster"); // für die folgenden Tests
    }

    /// <summary>Echte Videoplayer (soweit auf dem Testrechner vorhanden) und eine Store-App.</summary>
    private static void Players()
    {
        KillWindows();
        var minimized = MinimizeAll();
        var video = Path.Combine(AppContext.BaseDirectory, "video.mp4");
        var dock = new Rectangle(0, 0, W / 2, H - BarH);
        Microsoft.Win32.Registry.SetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\WindowsMediaPlayer", "GroupPrivacyAcceptance", 1);
        Microsoft.Win32.Registry.SetValue(@"HKEY_CURRENT_USER\Software\Microsoft\MediaPlayer\Preferences", "AcceptedPrivacyStatement", 1);

        foreach (var (name, exe, args, title, full) in new (string, string, string, string, byte[])[]
                 {
                     ("vlc", @"C:\Program Files\VideoLAN\VLC\vlc.exe", $"--no-qt-privacy-ask --no-qt-updates-notif --no-video-title-show --loop \"{video}\"", "VLC", new byte[] { 0x46 }),
                     ("wmplayer", @"C:\Program Files\Windows Media Player\wmplayer.exe", $"\"{video}\"", "Windows Media Player", new byte[] { 0x12, 0x0D }),
                     ("SystemSettings", @"C:\Windows\explorer.exe", "ms-settings:", "Settings", new byte[] { 0x5B, 0x10, 0x0D }),
                 })
        {
            bool store = name == "SystemSettings";
            if (!File.Exists(exe)) { Console.WriteLine($"  --     {name} ist nicht installiert"); continue; }
            Launch(exe, args);
            IntPtr h = IntPtr.Zero;
            if (!Until(() => (h = U.TopWindows().FirstOrDefault(w => U.IsWindowVisible(w) && U.Title(w).Contains(title) && U.Rect(w).Width > 200)) != IntPtr.Zero, 30, 250))
            {
                Console.WriteLine($"  --     {name}: kein Fenster");
                Shot(name + "_fehlt");
                Kill(name);
                continue;
            }
            Thread.Sleep(4000);
            Focus(h);
            U.Keys(0x11, 0x12, 0x25);
            Check($"{name} angedockt", Until(() => Near(U.Visible(h), dock), 5), U.Visible(h));
            Thread.Sleep(2500);
            Check("  im Fenster: nicht schwarz", !RightBlack());
            Shot($"{name}_fenster");
            for (int i = 1; i <= 2; i++)
            {
                Focus(h);
                U.SetCursorPos(W / 4, H / 2);
                U.Keys(full);
                Check($"  Vollbild {i}: andere Hälfte schwarz", Until(RightBlack, 10));
                if (!store) Check("  Video bleibt auf seiner Hälfte", IsGreen(W / 4, H / 2 - 100));
                if (name == "vlc") Check("  Volle Höhe, Leiste dahinter", Until(() => IsBlack(20, H - 6) && IsBlack(W / 4, H - 20), 3));
                Shot($"{name}_vollbild{i}");
                Console.WriteLine("         " + string.Join(" | ", U.TopWindows().Where(w => U.IsWindowVisible(w) && U.Pid(w) == U.Pid(h)).Select(w => $"{U.ClassName(w)} '{U.Title(w)}' {U.Rect(w)} {U.Styles(w)}")));
                U.Keys(full);
                Check($"  Vollbild {i} beendet: nicht mehr schwarz", Until(() => !RightBlack(), 4));
                Thread.Sleep(3500);
                Check("  bleibt so", !RightBlack());
                Check("  Fenster sitzt wieder genau", Near2(U.Visible(h), dock), U.Visible(h));
                if (!store) Check("  Titelleiste wieder da", U.HasCaption(h));
            }
            Shot($"{name}_danach");
            Kill(name);
            Thread.Sleep(1500);
        }
        foreach (var w in minimized) U.ShowWindow(w, 9);
        Thread.Sleep(500);
        OpenWindow("--window", "SmokeTest.exe", "Testfenster"); // für die folgenden Tests
    }

    private static bool Near2(Rectangle a, Rectangle b) =>
        Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1 && Math.Abs(a.Right - b.Right) <= 1 && Math.Abs(a.Bottom - b.Bottom) <= 1;

    private static Color Pixel(int x, int y)
    {
        using var bmp = new Bitmap(1, 1);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, bmp.Size);
        return bmp.GetPixel(0, 0);
    }

    /// <summary>Unten, wo sonst die linke Leiste liegt, ist das Testvideo zu sehen.</summary>
    private static bool SameAsVideo() => new[] { 20, 200, W / 4, W / 2 - 200 }.All(x => Pixel(x, H - 8) == Pixel(x, H / 3));

    private static bool IsGreen(int x, int y)
    {
        using var bmp = new Bitmap(1, 1);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, bmp.Size);
        var c = bmp.GetPixel(0, 0);
        return c.G > 120 && c.R < 60 && c.B < 60;
    }

    /// <summary>Rechte Hälfte komplett schwarz? (Stichproben, auch dort, wo die Leiste liegt)</summary>
    private static bool RightBlack()
    {
        using var bmp = new Bitmap(W / 2, H);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(W / 2, 0, 0, 0, bmp.Size);
        for (int x = 5; x < bmp.Width; x += 37)
            for (int y = 5; y < H; y += 11)
                if (x > bmp.Width - 420 && y > H - 260) continue; // Windows-Hinweise unten rechts
                else
                if ((bmp.GetPixel(x, y).ToArgb() & 0xFFFFFF) != 0) return false;
        return true;
    }

    private static bool IsBlack(int x, int y)
    {
        using var bmp = new Bitmap(1, 1);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, bmp.Size);
        return (bmp.GetPixel(0, 0).ToArgb() & 0xFFFFFF) == 0;
    }

    private static string Cfg() { try { return File.ReadAllText(Path.Combine(Data, "config.json")); } catch { return ""; } }

    /// <summary>Szene speichern, alles verstellen, wieder aufrufen – samt fehlendem Programm.</summary>
    private static void Scenes()
    {
        KillWindows();
        var minimized = MinimizeAll();
        var a = OpenWindow("--window", "SmokeTest.exe", "Testfenster");
        U.Keys(0x11, 0x12, 0x25); // links, ganze Hälfte
        Thread.Sleep(600);
        var b = OpenWindow("", "testapp.exe", "Zweitprogramm");
        var free = new Rectangle(W / 2 + 120, 90, 640, 420);
        U.SetWindowPos(b, IntPtr.Zero, free.X, free.Y, free.Width, free.Height, 0x14);
        Thread.Sleep(600);
        var half = new Rectangle(0, 0, W / 2, H - BarH);
        Check("Ausgangslage", Near(U.Visible(a), half) && Near(U.Rect(b), free), $"{U.Visible(a)} {U.Rect(b)}");

        Launch(_exe, "--save-scene \"Test Szene\"").WaitForExit(10000);
        Check("Szene gespeichert", Until(() => Cfg().Contains("Test Szene") && Cfg().Contains("exe:testapp.exe") && Cfg().Contains("Left:Full"), 5), Cfg());

        // Verstellen: A verschieben, B schließen, ein fremdes Fenster dazu
        Kill("testapp");
        U.SetWindowPos(a, IntPtr.Zero, W / 2 + 60, 200, 600, 400, 0x14);
        var c = OpenWindow("--other", "testapp2.exe", "Drittfenster");
        U.SetCursorPos(W / 4, H / 2);
        Launch(_exe, "--scene \"test szene\"").WaitForExit(10000);
        Check("Fenster wieder links", Until(() => Near(U.Visible(a), half), 5), U.Visible(a));
        Check("Fremdes Fenster minimiert", Until(() => U.IsIconic(c), 3));
        IntPtr b2 = IntPtr.Zero;
        Check("Fehlendes Programm gestartet", Until(() => (b2 = U.FindWindow(null, "Zweitprogramm")) != IntPtr.Zero && U.IsWindowVisible(b2), 15));
        Shot("szene_laeuft");
        Check("  an seinem Platz", Until(() => Near(U.Rect(b2), free), 5), U.Rect(b2));
        Thread.Sleep(2500);
        Check("  bleibt dort", Near(U.Rect(b2), free) && Near(U.Visible(a), half), $"{U.Rect(b2)} {U.Visible(a)}");
        Check("  fertig gemeldet", Until(() => LogText().Contains("Szene „Test Szene“ fertig"), 5));
        Shot("szene_fertig");

        // Minimiertes Fenster zurückholen, ohne es neu zu starten
        U.ShowWindow(b2, 6);
        U.ShowWindow(a, 6);
        Thread.Sleep(500);
        Launch(_exe, "--scene \"Test Szene\"").WaitForExit(10000);
        Check("Minimierte Fenster kommen zurück", Until(() => !U.IsIconic(a) && !U.IsIconic(b2) && Near(U.Visible(a), half) && Near(U.Rect(b2), free), 5), $"{U.Visible(a)} {U.Rect(b2)}");
        Check("  nicht doppelt gestartet", Process.GetProcessesByName("testapp").Length == 1);
        Kill("testapp2");

        // Tastenkürzel (und: Szene übersteht einen Neustart)
        Launch(_exe, "--quit").WaitForExit(15000);
        Until(() => Mains().Count == 0, 10);
        File.WriteAllText(Path.Combine(Data, "config.json"), Cfg().Replace("\"Hotkey\": 0", "\"Hotkey\": 1"));
        Launch(_exe, "--background");
        Check("Neustart", Until(BarsVisible, 20));
        Thread.Sleep(1500);
        U.ShowWindow(a, 6);
        Thread.Sleep(500);
        U.Keys(0x11, 0x12, 0x70);
        Check("Strg+Alt+F1 ruft die Szene auf", Until(() => !U.IsIconic(a) && Near(U.Visible(a), half), 5), U.Visible(a));
        foreach (var w in minimized) U.ShowWindow(w, 9);
    }

    /// <summary>Echtes Plugin gegen eine nachgestellte Stream-Deck-Software (lokaler WebSocket).</summary>
    private static void StreamDeck()
    {
        var deck = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Elgato", "StreamDeck");
        Directory.CreateDirectory(deck);
        Launch(_exe, "--install-streamdeck").WaitForExit(15000);
        var dir = Path.Combine(deck, "Plugins", "com.easywipe91.splitdesk.sdPlugin");
        var exe = Path.Combine(dir, "SplitDeskDeck.exe");
        Check("Plugin installiert", File.Exists(exe) && File.Exists(Path.Combine(dir, "scene.html")) && File.Exists(Path.Combine(dir, "images", "key.png")),
            Directory.Exists(dir) ? string.Join(", ", Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) : "kein Ordner");
        var manifest = File.ReadAllText(Path.Combine(dir, "manifest.json"));
        Check("Version eingetragen", Regex.IsMatch(manifest, @"""Version"": ""[1-9]?\d+\.\d+\.\d+\.0""") && !manifest.Contains("0.0.0.0"));
        Console.WriteLine($"         Plugin: {new FileInfo(exe).Length / 1024} KB");
        var id = Regex.Match(Cfg(), @"""Id"": ""(\w+)""").Groups[1].Value;

        using var sd = new FakeDeck();
        var plugin = Launch(exe, $"-port {sd.Port} -pluginUUID PLUGIN -registerEvent registerPlugin -info {{}}");
        Check("Plugin meldet sich an", Until(() => sd.Got("registerPlugin", "PLUGIN"), 15));
        string Ev(string ev, string payload = "{}") => $$$"""{"action":"com.easywipe91.splitdesk.scene","event":"{{{ev}}}","context":"T1","payload":{{{payload}}}}""";
        var settings = $$$"""{"settings":{"scene":"{{{id}}}"}}""";
        sd.Send(Ev("willAppear", settings));
        Check("Taste zeigt den Namen", Until(() => sd.Got("setTitle", "Test"), 8), sd.All());
        Check("Taste zeigt die Anordnung", Until(() => sd.Got("setImage", "data:image/svg"), 3));
        sd.Send(Ev("sendToPlugin", "{\"get\":\"scenes\"}"));
        Check("Auswahlliste gefüllt", Until(() => sd.Got("sendToPropertyInspector", "Test Szene"), 5));

        var a = U.FindWindow(null, "Testfenster");
        U.SetWindowPos(a, IntPtr.Zero, W / 2 + 60, 200, 600, 400, 0x14);
        Kill("testapp");
        int images = sd.Count("setImage");
        sd.Send(Ev("keyDown", settings));
        Check("Tastendruck ruft die Szene auf", Until(() => Near(U.Visible(a), new Rectangle(0, 0, W / 2, H - BarH)) && U.FindWindow(null, "Zweitprogramm") != IntPtr.Zero, 15), U.Visible(a));
        Check("Fortschritt auf der Taste", Until(() => sd.Count("setImage") >= images + 2, 8), sd.Count("setImage") - images);
        sd.Send(Ev("willAppear", "{\"settings\":{\"scene\":\"gibtsnicht\"}}").Replace("T1", "T2"));
        sd.Send(Ev("keyDown", "{\"settings\":{\"scene\":\"gibtsnicht\"}}").Replace("T1", "T2"));
        Check("Unbekannte Szene: Warnung", Until(() => sd.Got("showAlert", "T2"), 5));

        // Update des Plugins, während es läuft: alte .exe weicht, Plugin beendet sich selbst
        File.WriteAllText(Path.Combine(dir, "manifest.json"), manifest.Replace("\"Version\": \"", "\"Version\": \"9"));
        var bytes = File.ReadAllBytes(exe);
        File.Move(exe, exe + ".alt", true);
        File.WriteAllBytes(exe, bytes.Concat(new byte[] { 0 }).ToArray()); // andere Datei als in SplitDesk
        Launch(_exe, "--install-streamdeck").WaitForExit(15000);
        Check("Plugin erneuert", File.ReadAllBytes(exe).Length == bytes.Length && File.ReadAllText(Path.Combine(dir, "manifest.json")) == manifest);
        Check("Laufendes Plugin macht Platz", plugin.WaitForExit(12000));
        // Gemerkte Plätze der Testfenster wieder vergessen, sonst stören sie die folgenden Tests
        Launch(_exe, "--quit").WaitForExit(15000);
        Until(() => Mains().Count == 0, 10);
        Reset();
        Directory.Delete(deck, true);
        Launch(_exe, "--background");
        Check("Neustart", Until(BarsVisible, 20));
        Thread.Sleep(1500);
        OpenWindow("--window", "SmokeTest.exe", "Testfenster"); // für die folgenden Tests
    }

    /// <summary>Am Rand angedockter Fenster darf kein Desktop durchscheinen (dünner Rahmen und runde Ecken von Windows 11).</summary>
    private static void Edges()
    {
        KillWindows();
        MinimizeAll();
        var a = OpenWindow("--window", "SmokeTest.exe", "Testfenster");
        U.Keys(0x11, 0x12, 0x25);
        Thread.Sleep(1200);
        U.SetCursorPos(W * 3 / 4, H / 3);
        using var bmp = new Bitmap(W / 2 + 8, H);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
        int mid = H / 2, bot = H - BarH - 1;
        string C(int x, int y) => bmp.GetPixel(x, y).ToString()[6..];
        Console.WriteLine($"         {U.Rect(a)} sichtbar {U.Visible(a)}");
        Console.WriteLine("         links  " + string.Join(" ", Enumerable.Range(0, 4).Select(i => C(i, mid))));
        Console.WriteLine("         rechts " + string.Join(" ", Enumerable.Range(W / 2 - 4, 7).Select(i => C(i, mid))));
        Console.WriteLine("         oben   " + string.Join(" ", Enumerable.Range(0, 4).Select(i => C(W / 4, i))));
        Console.WriteLine("         unten  " + string.Join(" ", Enumerable.Range(bot - 3, 5).Select(i => C(W / 4, i))));
        Console.WriteLine("         Ecke   " + string.Join(" ", Enumerable.Range(0, 6).Select(i => C(i, bot - i))));
        bool Steel(int x, int y) => bmp.GetPixel(x, y) is { R: 70, G: 130, B: 180 };
        Check("Links bis zum Rand", Steel(0, mid));
        Check("Rechts bis zur Mitte", Steel(W / 2 - 1, mid));
        Check("Unten bis zur Leiste", Steel(W / 4, bot));
        Check("Ecke nicht abgerundet", Steel(0, bot));
        Shot("raender");
        U.Keys(0x11, 0x12, 0x27); // auf die rechte Hälfte
        Thread.Sleep(900);
        Check("Rechte Hälfte ebenso", Pixel(W / 2, mid) is { R: 70, G: 130, B: 180 } && Pixel(W - 1, mid) is { R: 70, G: 130, B: 180 }, U.Visible(a));
    }

    /// <summary>Große Vorschau, Musiktasten und Dateien über die Leiste ziehen.</summary>
    private static void Previews()
    {
        KillWindows();
        MinimizeAll();
        // Große Vorschau eines minimierten Fensters
        var a = OpenWindow("--window", "SmokeTest.exe", "Testfenster");
        U.SetWindowPos(a, IntPtr.Zero, 200, 150, 700, 500, 0x14);
        Thread.Sleep(500);
        U.ShowWindow(a, 6);
        bool Steel() => Pixel(500, 350) is { R: 70, G: 130, B: 180 };
        Check("Fenster minimiert", Until(() => !Steel(), 3));
        Check("Testfenster in der Leiste", Until(() => LastBar().Contains("g:smoketest.exe="), 6));
        var icon = Pos("g:smoketest.exe");
        Hover(icon);
        Check("Vorschaubild erscheint", Until(() => Popup(150, 120) != IntPtr.Zero, 4));
        Check("  noch keine große Vorschau", !Steel());
        var r = U.Rect(Popup(150, 120));
        Hover(new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
        Check("Große Vorschau", Until(Steel, 3));
        Shot("grosse_vorschau");
        Check("  Fenster bleibt minimiert", U.IsIconic(a));
        Hover(new Point(W * 3 / 4, H / 3));
        Check("  verschwindet wieder", Until(() => !Steel() && Popup(150, 120) == IntPtr.Zero, 3));

        // Musiktasten
        var m = OpenWindow("--media", "testapp2.exe", "Musik");
        Thread.Sleep(1500);
        Hover(Pos("g:testapp2.exe"));
        Check("Vorschau des Players", Until(() => Popup(150, 120) != IntPtr.Zero, 4));
        Thread.Sleep(1200);
        r = U.Rect(Popup(150, 120));
        Check("  mit Tasten", r.Height > 175, r);
        Shot("musiktasten");
        Hover(new Point(r.X + r.Width / 2, r.Bottom - 24));
        U.Click();
        Check("Pause kommt an", Until(() => U.Title(m).Contains("Pause"), 5), U.Title(m));
        Hover(new Point(r.X + r.Width / 2 + 46, r.Bottom - 24));
        U.Click();
        Check("Weiter kommt an", Until(() => U.Title(m).Contains("Next"), 5), U.Title(m));
        Hover(new Point(W * 3 / 4, H / 3));
        Kill("testapp2");
        Thread.Sleep(800);

        // Datei über ein Symbol ziehen: verdecktes bzw. minimiertes Fenster kommt nach vorne und nimmt sie an
        var target = OpenWindow("--drop", "testapp2.exe", "Ablage");
        U.SetWindowPos(target, IntPtr.Zero, 200, 150, 700, 500, 0x14);
        U.ShowWindow(target, 6);
        var source = OpenWindow("--source", "SmokeTest.exe", "Quelle");
        U.SetWindowPos(source, IntPtr.Zero, W / 2 + 100, 150, 500, 300, 0x14);
        Focus(source);
        Drag(new Point(W / 2 + 300, 320), Pos("g:testapp2.exe"), target, new Point(500, 400));
        Check("Fenster kommt beim Ziehen nach vorne", !U.IsIconic(target));
        Check("Datei angenommen", Until(() => U.Title(target).Contains("abgelegt"), 3), U.Title(target));
        Shot("abgelegt");

        // Das Gleiche mit dem echten Explorer
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ziehtest")).FullName;
        File.WriteAllText(Path.Combine(dir, "probe.txt"), "x");
        U.ShowWindow(target, 6);
        Process.Start("explorer.exe", dir)?.Dispose();
        IntPtr ex = IntPtr.Zero;
        Check("Explorer offen", Until(() => (ex = U.TopWindows().FirstOrDefault(h => U.ClassName(h) == "CabinetWClass" && U.Title(h).Contains("ziehtest"))) != IntPtr.Zero, 15));
        U.SetWindowPos(ex, IntPtr.Zero, W / 2 + 40, 60, 860, 600, 0x14);
        Thread.Sleep(2500);
        var file = System.Windows.Automation.AutomationElement.FromHandle(ex).FindFirst(System.Windows.Automation.TreeScope.Descendants,
            new System.Windows.Automation.OrCondition(
                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.NameProperty, "probe.txt"),
                new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.NameProperty, "probe")));
        Check("Datei im Explorer gefunden", file != null);
        if (file != null)
        {
            var b = file.Current.BoundingRectangle;
            Focus(ex);
            Drag(new Point((int)b.X + 30, (int)(b.Y + b.Height / 2)), Pos("g:testapp2.exe"), target, new Point(500, 400));
            Check("  Fenster kommt nach vorne", !U.IsIconic(target));
            Check("  Datei angenommen", Until(() => U.Title(target).Contains("2 abgelegt"), 3), U.Title(target));
        }
        Shot("explorer");
        U.PostMessage(ex, 0x10, IntPtr.Zero, IntPtr.Zero);

        // Fenster über die Leiste schieben oder Text markieren darf nichts auslösen
        U.ShowWindow(target, 6);
        Focus(source);
        var s = U.Rect(source);
        U.SetCursorPos(s.X + 150, s.Y + 12);
        U.Button(true);
        Glide(new Point(s.X + 150, s.Y + 12), Pos("g:testapp2.exe"));
        Thread.Sleep(1200);
        Check("Fenster ziehen löst nichts aus", U.IsIconic(target));
        Glide(Pos("g:testapp2.exe"), new Point(W * 3 / 4, H / 3));
        U.Button(false);
        KillWindows();
        OpenWindow("--window", "SmokeTest.exe", "Testfenster"); // für die folgenden Tests
    }

    private static void Hover(Point p)
    {
        U.SetCursorPos(p);
        U.Move(1);
        Thread.Sleep(60);
        U.Move(-1);
    }

    private static void Glide(Point from, Point to)
    {
        for (int i = 1; i <= 20; i++)
        {
            U.SetCursorPos(from.X + (to.X - from.X) * i / 20, from.Y + (to.Y - from.Y) * i / 20);
            U.Move(0);
            Thread.Sleep(25);
        }
    }

    private static void Drag(Point from, Point icon, IntPtr target, Point drop)
    {
        U.SetCursorPos(from);
        Thread.Sleep(200);
        U.Button(true);
        Thread.Sleep(200);
        Glide(from, new Point(from.X + 40, from.Y + 40));
        Glide(new Point(from.X + 40, from.Y + 40), icon);
        Until(() => !U.IsIconic(target), 4);
        Thread.Sleep(300);
        Glide(icon, drop);
        Thread.Sleep(300);
        U.Button(false);
        Thread.Sleep(300);
    }

    /// <summary>
    /// Wie bei Steam: Das Fenster gehört einem Hilfsprogramm in einem Unterordner, und genau das wurde früher angeheftet.
    /// Der Pin muss sich auf das eigentliche Programm umstellen und es starten.
    /// </summary>
    private static void HelperPin()
    {
        KillWindows();
        var own = Path.GetDirectoryName(Environment.ProcessPath!)!;
        var root = Path.Combine(Path.GetTempPath(), "DemoApp");
        var sub = Path.Combine(root, "bin", "cef", "cef.win64");
        Directory.CreateDirectory(sub);
        foreach (var dir in new[] { root, sub })
            foreach (var f in Directory.GetFiles(own, "*.dll").Concat(Directory.GetFiles(own, "*.json")))
                File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
        var main = Path.Combine(root, "demo.exe");
        var helper = Path.Combine(sub, "demowebhelper.exe");
        File.Copy(Environment.ProcessPath!, main, true);
        File.Copy(Environment.ProcessPath!, helper, true);

        Launch(_exe, "--quit").WaitForExit(15000);
        Until(() => Mains().Count == 0, 10);
        var cfg = System.Text.Json.Nodes.JsonNode.Parse(Cfg())!;
        cfg["ExtraPins"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["Path"] = helper, ["Name"] = "Demo Client WebHelper" });
        cfg["TaskbarOrder"] = new System.Text.Json.Nodes.JsonArray(helper.ToLowerInvariant());
        File.WriteAllText(Path.Combine(Data, "config.json"), cfg.ToJsonString());
        Launch(_exe, "--background");
        Check("Neustart", Until(BarsVisible, 20));
        Check("Pin auf das Hauptprogramm umgestellt", Until(() => Cfg().Contains("DemoApp\\\\demo.exe") && !Cfg().Contains("demowebhelper"), 8), Cfg());

        Launch(helper, "--other");
        IntPtr h = IntPtr.Zero;
        Until(() => (h = U.FindWindow(null, "Drittfenster")) != IntPtr.Zero, 15);
        Thread.Sleep(1500);
        Check("Fenster des Hilfsprogramms beim Pin, nur ein Symbol", Regex.Matches(LastBar(), "g:demo").Count == 1, LastBar());
        Kill("demowebhelper");
        Thread.Sleep(1200);
        U.SetCursorPos(LastBar().Contains("g:demo.exe=") ? Pos("g:demo.exe") : Pos("g:" + main.ToLowerInvariant()));
        U.Click();
        Check("Klick startet das Hauptprogramm", Until(() => (h = U.FindWindow(null, "Demo gestartet")) != IntPtr.Zero && U.IsWindowVisible(h), 15));
        Check("  Fenster ist vorne", Until(() => U.Foreground() == h, 4));
        Shot("hilfsprogramm");
        Kill("demo");

        Launch(_exe, "--quit").WaitForExit(15000);
        Until(() => Mains().Count == 0, 10);
        Reset();
        Launch(_exe, "--background");
        Until(BarsVisible, 20);
        Thread.Sleep(1500);
        OpenWindow("--window", "SmokeTest.exe", "Testfenster"); // für die folgenden Tests
    }

    private static string JumpMarker => Path.Combine(Path.GetTempPath(), "sprungliste-ok.txt");

    /// <summary>Echte Sprungliste für das Testprogramm anlegen, wie es Programme selbst tun.</summary>
    private static void MakeJumpList()
    {
        File.Delete(JumpMarker);
        var list = new System.Windows.Shell.JumpList();
        foreach (var (title, category) in new[] { ("Sprungtest", (string?)null), ("Zweite Aufgabe", null), ("Eigener Eintrag", "Eigene Gruppe") })
            list.JumpItems.Add(new System.Windows.Shell.JumpTask
            {
                Title = title, CustomCategory = category, Arguments = "--jump " + title.Length,
                ApplicationPath = Environment.ProcessPath, IconResourcePath = Environment.ProcessPath,
            });
        list.ShowRecentCategory = true;
        System.Windows.Shell.JumpList.AddToRecentCategory(new System.Windows.Shell.JumpTask
            { Title = "Letzte Datei", Arguments = "--jump recent", ApplicationPath = Environment.ProcessPath });
        list.Apply();
    }

    private static void JumpList()
    {
        MakeJumpList();
        if (!LastBar().Contains("g:smoketest.exe=")) OpenWindow("--window", "SmokeTest.exe", "Testfenster");
        Check("Testfenster in der Leiste", Until(() => LastBar().Contains("g:smoketest.exe="), 6));
        U.SetCursorPos(Pos("g:smoketest.exe"));
        Thread.Sleep(300);
        U.Click(right: true);
        Check("Sprungliste im Rechtsklick-Menü", Until(() => LogText().Contains("Eigene Gruppe: Eigener Eintrag") && LogText().Contains("| Aufgaben: Sprungtest, Zweite Aufgabe"), 8));
        Check("Zuletzt verwendet", LogText().Contains("Zuletzt verwendet: Letzte Datei"));
        Thread.Sleep(700);
        Shot("sprungliste");
        var r = U.Rect(Popup(150, 150));
        U.SetCursorPos(r.X + 60, r.Y + 4 + 28 + 18); // erster Eintrag unter der Überschrift
        Thread.Sleep(300);
        U.Click();
        Check("Klick startet den Eintrag", Until(() => File.Exists(JumpMarker), 10));

        // Explorer: angeheftete Ordner
        Process.Start(new ProcessStartInfo("explorer.exe", "C:\\") { UseShellExecute = true });
        Check("Explorer in der Leiste", Until(() => LastBar().Contains("g:explorer.exe="), 15));
        if (LastBar().Contains("g:explorer.exe="))
        {
            U.SetCursorPos(Pos("g:explorer.exe"));
            Thread.Sleep(300);
            U.Click(right: true);
            Check("Schnellzugriff beim Explorer", Until(() => LogText().Contains("TEST Sprungliste: Schnellzugriff"), 8));
            Thread.Sleep(500);
            Shot("sprungliste_explorer");
            U.Keys(0x1B);
            foreach (var h in U.TopWindows().Where(h => U.ClassName(h) == "CabinetWClass")) U.PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
        }
        foreach (var l in LogText().Split('\n').Where(l => l.Contains("Sprungliste"))) Console.WriteLine("        " + l.Trim());
    }

    private static void Menus()
    {
        U.SetCursorPos(W / 4, H / 3);
        U.Keys(0x5B);
        Check("Startmenü öffnet", Until(() => Popup(400, 500) != IntPtr.Zero, 4));
        Thread.Sleep(2500);
        Shot("startmenue");
        U.Type("cmd");
        Thread.Sleep(1200);
        Shot("startmenue_suche");
        U.Keys(0x1B);
        if (!Until(() => Popup(400, 500) == IntPtr.Zero, 1)) U.Keys(0x1B);
        Check("Esc schließt das Startmenü", Until(() => Popup(400, 500) == IntPtr.Zero, 3));

        foreach (var (part, name) in new[] { ("system", "Sound-Menü"), ("clock", "Kalender") })
        {
            Thread.Sleep(600);
            U.SetCursorPos(Pos(part));
            U.Click();
            Check($"{name} öffnet", Until(() => Popup(250, 150) != IntPtr.Zero, 6));
            Thread.Sleep(1500);
            Shot(part == "system" ? "sound" : "kalender");
            U.Keys(0x1B);
            Check($"{name} schließt", Until(() => Popup(250, 150) == IntPtr.Zero, 3));
        }

        // Früherer Absturz: Programm schließt sich, während sein Rechtsklick-Menü offen ist
        Check("Testfenster in der Leiste", Until(() => LastBar().Contains("g:smoketest.exe="), 6));
        U.SetCursorPos(Pos("g:smoketest.exe"));
        Thread.Sleep(300);
        U.Click(right: true);
        Check("Rechtsklick-Menü öffnet", Until(() => Popup(150, 150) != IntPtr.Zero, 4));
        Thread.Sleep(500);
        Shot("kontextmenue");
        // Rechtsklick auf den Programmnamen öffnet ein zweites Menü, statt das Programm zu starten
        int windows = Process.GetProcessesByName("SmokeTest").Length;
        var entry = Regex.Matches(LogText(), @"TEST Eintrag=(-?\d+),(-?\d+)").Last();
        U.SetCursorPos(new System.Drawing.Point(int.Parse(entry.Groups[1].Value), int.Parse(entry.Groups[2].Value)));
        Thread.Sleep(300);
        U.Click(right: true);
        Check("Rechtsklick auf den Programmnamen: zweites Menü", Until(() => Popups(150, 100) == 2, 4));
        Check("Zweites Menü enthält den Dateispeicherort", Until(() => Regex.IsMatch(LogText(), "TEST Untermenü: .*(Dateispeicherort öffnen|Open file location)"), 3));
        Thread.Sleep(800);
        Shot("kontextmenue_zweites");
        Check("Programm wurde dabei nicht gestartet", Process.GetProcessesByName("SmokeTest").Length == windows);
        U.Keys(0x1B);
        Check("Esc schließt nur das zweite Menü", Until(() => Popups(150, 100) == 1, 3));
        Thread.Sleep(500);
        Check("Erstes Menü bleibt offen", Popups(150, 100) == 1);
        U.Click(right: true);
        Check("Zweites Menü öffnet erneut", Until(() => Popups(150, 100) == 2, 4));
        U.SetCursorPos(new System.Drawing.Point(W * 3 / 4, H / 3));
        Thread.Sleep(200);
        U.Click();
        Check("Klick daneben schließt beide", Until(() => Popups(150, 100) == 0, 3));

        U.SetCursorPos(Pos("g:smoketest.exe"));
        Thread.Sleep(300);
        U.Click(right: true);
        Check("Rechtsklick-Menü öffnet wieder", Until(() => Popup(150, 150) != IntPtr.Zero, 4));
        Thread.Sleep(500);
        var menu = U.Rect(Popup(150, 150));
        int pid = MainPid();
        KillWindows();
        Thread.Sleep(2500);
        for (int y = menu.Bottom - 10; y > menu.Top; y -= 12) { U.SetCursorPos(menu.X + 40, y); Thread.Sleep(40); }
        Thread.Sleep(500);
        Check("Kein Absturz, wenn das Programm dabei endet", MainPid() == pid && pid != 0);
        U.Keys(0x1B);
    }

    /// <summary>Akkuanzeige der Maus aus einem nachgestellten Synapse-Protokoll.</summary>
    private static void Battery()
    {
        var logs = Path.Combine(Path.GetTempPath(), "synapse-test");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "systray_systrayv2.log"),
            "[2026-12-26 15:59:00.000] info: connectingDeviceData: [{\"hasBattery\":true,\"name\":{\"en\":\"Razer Naga Pro\"},\"powerStatus\":{\"chargingStatus\":\"NoCharge_BatteryFull\",\"level\":73}}]\n" +
            "[2026-12-26 16:00:00.000] info: connectingDeviceData: [{\"hasBat"); // halb geschriebene Zeile
        // ältere Datei mit jüngerer Änderungszeit und Synapses Platzhalter „off, 0 %“: darf nicht gewinnen
        File.WriteAllText(Path.Combine(logs, "systray_systrayv21.log"),
            "[2026-12-26 10:00:00.000] info: connectingDeviceData: [{\"hasBattery\":true,\"name\":{\"en\":\"Razer Naga Pro\"},\"powerStatus\":{\"chargingStatus\":\"NoCharge_BatteryFull\",\"level\":20}}]\n" +
            "[2026-12-26 10:00:01.000] info: connectingDeviceData: [{\"hasBattery\":true,\"name\":{\"en\":\"Razer Naga Pro\"},\"powerStatus\":{\"chargingStatus\":\"off\",\"level\":0}}]\n");
        Environment.SetEnvironmentVariable("SPLITDESK_SYNAPSE_DIR", logs);

        foreach (var (style, shot) in new[] { (2, "akku_zahl"), (1, "akku_symbol"), (0, "akku_aus") })
        {
            Launch(_exe, "--quit").WaitForExit(15000);
            Until(() => Mains().Count == 0, 10);
            var cfg = System.Text.Json.Nodes.JsonNode.Parse(Cfg())!.AsObject();
            cfg["MouseBatteryStyle"] = style;
            File.WriteAllText(Path.Combine(Data, "config.json"), cfg.ToJsonString());
            int before = Regex.Matches(LogText(), "Akku: Razer Naga Pro 73 %").Count;
            Launch(_exe, "--background");
            Check($"Neustart (Akkuanzeige {style})", Until(BarsVisible, 20));
            if (style != 0)
                Check("Akkustand aus dem Protokoll gelesen",
                    Until(() => Regex.Matches(LogText(), "Akku: Razer Naga Pro 73 %").Count > before, 10));
            Check(style != 0 ? "Akku steht in der Leiste" : "Akku ausgeblendet", Until(() => LastBar().Contains(" akku=") == (style != 0), 10));
            Thread.Sleep(2500);
            Shot(shot);
        }

        // Nach dem Start findet Synapse die Maus noch nicht: der gemerkte Stand steht da, bis ein neuer kommt
        Launch(_exe, "--quit").WaitForExit(15000);
        Until(() => Mains().Count == 0, 10);
        var again = System.Text.Json.Nodes.JsonNode.Parse(Cfg())!.AsObject();
        again["MouseBatteryStyle"] = 2;
        File.WriteAllText(Path.Combine(Data, "config.json"), again.ToJsonString());
        File.Delete(Path.Combine(logs, "systray_systrayv21.log"));
        var log = Path.Combine(logs, "systray_systrayv2.log");
        File.WriteAllText(log, "[2026-12-26 17:00:00.000] info: connectingDeviceData: []\n");
        Launch(_exe, "--background");
        Check("Letzter Akkustand direkt nach dem Start",
            Until(() => LogText().Contains("Akku: Razer Naga Pro 73 % (letzter Stand)"), 20) && Until(() => LastBar().Contains(" akku="), 10));
        File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] info: connectingDeviceData: [{{\"hasBattery\":true,\"name\":{{\"en\":\"Razer Naga Pro\"}},\"powerStatus\":{{\"chargingStatus\":\"Charging\",\"level\":55}}}}]\n");
        Check("Neuer Wert ersetzt den gemerkten", Until(() => LogText().Contains("Akku: Razer Naga Pro 55 % (lädt)"), 45));
        File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] info: connectingDeviceData: []\n");
        Check("Maus danach getrennt: Akku weg", Until(() => !LastBar().Contains(" akku="), 45));

        // Direkte Abfrage: Empfänger steckt, Maus schläft erst und wacht dann auf (ohne neuen Synapse-Eintrag)
        Launch(_exe, "--quit").WaitForExit(15000);
        Until(() => Mains().Count == 0, 10);
        var mouse = Path.Combine(logs, "mouse.txt");
        File.WriteAllText(mouse, "");
        Launch(_exe, "--background");
        Check("Schlafende Maus: letzter Stand", Until(() => LogText().Contains("Akku: Razer Naga Pro 55 % (letzter Stand)"), 20));
        File.WriteAllText(mouse, "226 0");
        Check("Maus wach: direkt gelesen", Until(() => LogText().TrimEnd().Contains("Akku: Razer Naga Pro 88 %"), 15));
        File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] info: connectingDeviceData: [{{\"hasBattery\":true,\"name\":{{\"en\":\"Razer Naga Pro\"}},\"powerStatus\":{{\"chargingStatus\":\"Charging\",\"level\":89}}}}]\n");
        Check("Neuerer Synapse-Eintrag zählt", Until(() => LogText().Contains("Akku: Razer Naga Pro 89 % (lädt)"), 45));
        File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] info: connectingDeviceData: []\n");
        Thread.Sleep(35000);
        Check("Maus eingeschlafen: Akku bleibt stehen", LastBar().Contains(" akku=")
            && LogText().Split('\n').Last(l => l.Contains("  Akku: Razer")).Contains("89 %"));
        Check("HID-Geräte aufgelistet", Regex.IsMatch(LogText(), @"TEST HID: [1-9]\d* Geräte"));
        File.Delete(mouse);
        Environment.SetEnvironmentVariable("SPLITDESK_SYNAPSE_DIR", null);
    }

    private static void SecondStart()
    {
        Launch(_exe, "");
        IntPtr s = IntPtr.Zero;
        Check("Zweiter Start öffnet die Einstellungen", Until(() => (s = OwnWindows().FirstOrDefault(h => U.Title(h).StartsWith("SplitDesk –"))) != IntPtr.Zero, 8));
        Thread.Sleep(1200);
        Shot("einstellungen");
        for (int i = 0; i < 4 && s != IntPtr.Zero; i++) { Focus(s); U.Keys(0x11, 0x09); Thread.Sleep(250); } // Reiter „Szenen“
        Thread.Sleep(600);
        Shot("einstellungen_szenen");
        if (s != IntPtr.Zero) U.PostMessage(s, 0x10, IntPtr.Zero, IntPtr.Zero);
        Check("Nur eine Instanz", Until(() => Mains().Count == 1, 5));
    }

    private static void Watchdog()
    {
        int old = MainPid();
        Process.GetProcessById(old).Kill();
        Check("Nach Absturz automatisch neu gestartet", Until(() => MainPid() is var p && p != 0 && p != old && BarsVisible(), 25));
        Thread.Sleep(2000);
    }

    private static void Quit()
    {
        int crashes = Regex.Matches(LogText(), "unerwartet beendet").Count;
        Launch(_exe, "--quit").WaitForExit(15000);
        Check("Sauber beendet", Until(() => Mains().Count == 0, 10));
        Thread.Sleep(4000);
        Check("Kein Neustart durch den Wächter", Mains().Count == 0 && Regex.Matches(LogText(), "unerwartet beendet").Count == crashes);
        Check("Windows-Taskleiste wieder da", !_explorerSeen || Until(ExplorerBarVisible, 5));
    }

    private static void Update()
    {
        var exe = PrepareUpdateDir();
        using var srv = new UpdateServer(exe, goodChecksum: true);
        Environment.SetEnvironmentVariable("SPLITDESK_TEST_API", srv.Api);
        Reset(autoUpdate: true);
        Launch(exe, "--background");
        Check("Start vor dem Update", Until(BarsVisible, 20));
        int old = MainPid();
        Check("Update geladen und neu gestartet", Until(() => MainPid() is var p && p != 0 && p != old && BarsVisible(), 70));
        Check("Alte Version aufgehoben", File.Exists(exe + ".old"));
        Thread.Sleep(2000);
        Shot("nach_update");
        KillAll();
    }

    private static void BadUpdate()
    {
        var exe = PrepareUpdateDir();
        using var srv = new UpdateServer(exe, goodChecksum: false);
        Environment.SetEnvironmentVariable("SPLITDESK_TEST_API", srv.Api);
        Reset(autoUpdate: true);
        Launch(exe, "--background");
        Check("Start", Until(BarsVisible, 20));
        int old = MainPid();
        Check("Beschädigter Download abgelehnt", Until(() => Regex.IsMatch(LogText(), "Update-Download: (Prüfsumme|Checksum)"), 50));
        Thread.Sleep(3000);
        Check("Läuft unverändert weiter", MainPid() == old && !File.Exists(exe + ".old") && !File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "SplitDesk.new.exe")));
        KillAll();
        Environment.SetEnvironmentVariable("SPLITDESK_TEST_API", null);
    }

    private static void Rollback()
    {
        var exe = PrepareUpdateDir();
        File.Copy(exe, exe + ".old");
        Reset();
        var v = FileVersionInfo.GetVersionInfo(exe).ProductVersion!.Split('+')[0];
        File.WriteAllText(Path.Combine(Data, "update.json"), $$"""{"From":"0.0.1","To":"{{v}}","Starts":2}""");
        Launch(exe, "--background");
        Check("Fehlerhafte Version beiseite gelegt", Until(() => File.Exists(exe + ".failed"), 15));
        Check("Vorherige Version läuft", Until(BarsVisible, 25));
        Check("Fehlerhafte Version wird übersprungen", File.ReadAllText(Path.Combine(Data, "config.json")).Contains($"\"SkippedVersion\": \"{v}\""));
        KillAll();
    }

    // ---------------- Hilfen ----------------

    private static string PrepareUpdateDir()
    {
        KillAll();
        var dir = Path.Combine(Path.GetTempPath(), "sd-update");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "SplitDesk.exe");
        File.Copy(_exe, exe);
        return exe;
    }

    private static void Check(string what, bool ok, object? got = null)
    {
        Console.WriteLine($"  {(ok ? "ok    " : "FEHLER")} {what}{(!ok && got != null ? $"  → {got}" : "")}");
        if (ok) return;
        Failed.Add(what);
        Shot("fehler");
    }

    private static bool Until(Func<bool> cond, double seconds, int stepMs = 50)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            try { if (cond()) return true; } catch { }
            Thread.Sleep(stepMs);
        } while (sw.Elapsed.TotalSeconds < seconds);
        return false;
    }

    private static Process Launch(string exe, string args) =>
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false })!;

    private static IntPtr OpenWindow(string arg, string exeName, string title)
    {
        var self = Environment.ProcessPath!;
        var exe = Path.Combine(Path.GetDirectoryName(self)!, exeName);
        if (!File.Exists(exe)) File.Copy(self, exe); // gleicher Test, anderer Programmname (für die Spiele-Erkennung)
        Launch(exe, arg);
        IntPtr h = IntPtr.Zero;
        if (!Until(() => (h = U.FindWindow(null, title)) != IntPtr.Zero && U.IsWindowVisible(h), 15)) throw new Exception($"{title} öffnet nicht");
        Thread.Sleep(800);
        Focus(h);
        return h;
    }

    private static void Focus(IntPtr h)
    {
        for (int i = 0; i < 5 && U.Foreground() != h; i++)
        {
            var r = U.Rect(h);
            U.SetForegroundWindow(h);
            Thread.Sleep(150);
            if (U.Foreground() == h) return;
            U.SetCursorPos(r.X + r.Width / 2, r.Y + r.Height / 2);
            U.Click();
            Thread.Sleep(300);
        }
    }

    private static List<Process> Mains()
    {
        var list = new List<Process>();
        foreach (var p in Process.GetProcessesByName("SplitDesk"))
            // leere Befehlszeile = Prozess beendet sich gerade (z. B. der Wächter)
            if (U.CommandLine(p) is { Length: > 0 } c && !c.Contains("--watchdog")) list.Add(p);
        return list;
    }

    private static int MainPid() => Mains().FirstOrDefault()?.Id ?? 0;

    private static void Kill(string name)
    {
        foreach (var p in Process.GetProcessesByName(name))
            if (p.Id != Environment.ProcessId) try { p.Kill(); p.WaitForExit(5000); } catch { }
    }

    private static void KillWindows() { Kill("SmokeTest"); Kill("testapp"); Kill("testapp2"); Kill("testgame"); Kill("testvideo"); }

    private static void KillAll()
    {
        // Wächter zuerst, sonst startet er SplitDesk wieder
        for (int i = 0; i < 3; i++)
        {
            foreach (var p in Process.GetProcessesByName("SplitDesk").OrderByDescending(p => U.CommandLine(p).Contains("--watchdog")))
                try { p.Kill(); p.WaitForExit(5000); } catch { }
            Thread.Sleep(300);
        }
        KillWindows();
    }

    private static List<IntPtr> OwnWindows()
    {
        var pids = Mains().Select(p => p.Id).ToHashSet();
        return U.TopWindows().Where(h => pids.Contains(U.Pid(h)) && U.IsWindowVisible(h)).ToList();
    }

    private static bool IsBar(IntPtr h) => U.Rect(h) is { Height: BarH } r && r.Bottom == H && r.Width == W / 2;
    private static bool BarsVisible() => OwnWindows().Count(IsBar) == 2;

    /// <summary>Offenes Menü/Flyout von SplitDesk ab dieser Größe.</summary>
    private static int Popups(int minW, int minH) => FindPopups(minW, minH).Count();
    private static IntPtr Popup(int minW, int minH) => FindPopups(minW, minH).FirstOrDefault();
    private static IEnumerable<IntPtr> FindPopups(int minW, int minH) => OwnWindows().Where(h =>
        !IsBar(h) && U.Title(h).Length == 0 && !U.ClassName(h).StartsWith("Shell_") && U.Rect(h) is var r
        && r.Width >= minW && r.Height >= minH && r.Width < W / 2 && r.Bottom <= H - BarH + 2 && r.X >= 0 && r.Y >= 0);

    private static bool _explorerSeen;

    private static bool ExplorerBarVisible()
    {
        foreach (var h in U.TopWindows().Where(h => U.ClassName(h) == "Shell_TrayWnd"))
        {
            string name;
            try { name = Process.GetProcessById(U.Pid(h)).ProcessName; } catch { continue; }
            if (!name.Equals("explorer", StringComparison.OrdinalIgnoreCase)) continue;
            _explorerSeen = true;
            if (U.IsWindowVisible(h)) return true;
        }
        return false;
    }

    private static string LogText()
    {
        try
        {
            using var fs = new FileStream(Path.Combine(Data, "log.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(fs, Encoding.UTF8).ReadToEnd();
        }
        catch { return ""; }
    }

    private static string LastBar() => LogText().Split('\n').LastOrDefault(l => l.Contains("TEST bar=0 ")) ?? "";

    private static Point Pos(string part)
    {
        var m = Regex.Match(LastBar(), " " + Regex.Escape(part) + @"=(-?\d+),(-?\d+)");
        if (!m.Success) throw new Exception($"{part} nicht in der Leiste gefunden: {LastBar()}");
        return new Point(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
    }

    private static bool Near(Rectangle a, Rectangle b) =>
        Math.Abs(a.X - b.X) <= 3 && Math.Abs(a.Y - b.Y) <= 3 && Math.Abs(a.Right - b.Right) <= 3 && Math.Abs(a.Bottom - b.Bottom) <= 3;

    private static void Shot(string name)
    {
        try
        {
            using var bmp = new Bitmap(W, H);
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
            bmp.Save(Path.Combine(_shots, $"{++_shotNo:00}_{name}.png"), ImageFormat.Png);
        }
        catch (Exception ex) { Console.WriteLine("  Screenshot: " + ex.Message); }
    }
}

/// <summary>Normales Fenster bzw. „Spiel“, das die Maus selbst ständig einfängt, solange es vorne ist.</summary>
internal sealed class TestWindow : Form
{
    private readonly System.Windows.Forms.Timer _t = new() { Interval = 100 };

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x8001) { var b = Bounds; FormBorderStyle = FormBorderStyle.Sizable; Bounds = b; return; }
        if (m.Msg == 0x8002) { FormBorderStyle = FormBorderStyle.None; Bounds = Screen.PrimaryScreen!.Bounds; return; }
        base.WndProc(ref m);
    }

    public TestWindow(bool game, bool video = false, string? name = null)
    {
        Text = name ?? (game ? "Testspiel" : video ? "Testvideo" : "Testfenster");
        BackColor = name != null ? Color.Peru : game ? Color.DarkRed : video ? Color.DarkGreen : Color.SteelBlue;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(200, 150, 700, 500);
        if (video)
        {
            // wie ein Browser: erst normales Fenster, dann Vollbild über den ganzen Monitor
            _t.Interval = 1200;
            _t.Tick += (_, _) => { _t.Stop(); FormBorderStyle = FormBorderStyle.None; Bounds = Screen.PrimaryScreen!.Bounds; };
            _t.Start();
        }
        if (!game) return;
        _t.Tick += (_, _) =>
        {
            if (U.Foreground() == Handle && Bounds.Contains(Cursor.Position)) Cursor.Clip = Bounds;
        };
        _t.Start();
    }
}

/// <summary>Meldet sich bei Windows als Musik-Player an und zeigt gedrückte Medientasten im Titel.</summary>
internal sealed class MediaWindow : Form
{
    private Windows.Media.SystemMediaTransportControls? _smtc;

    public MediaWindow()
    {
        Text = "Musik";
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(1100, 200, 600, 400);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _smtc = Windows.Media.SystemMediaTransportControlsInterop.GetForWindow(Handle);
        _smtc.IsEnabled = _smtc.IsPlayEnabled = _smtc.IsPauseEnabled = _smtc.IsNextEnabled = true;
        _smtc.DisplayUpdater.Type = Windows.Media.MediaPlaybackType.Music;
        _smtc.DisplayUpdater.MusicProperties.Title = "Testlied";
        _smtc.DisplayUpdater.Update();
        _smtc.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Playing;
        _smtc.ButtonPressed += (s, a) => BeginInvoke(() =>
        {
            Text = "Musik " + a.Button;
            if (a.Button == Windows.Media.SystemMediaTransportControlsButton.Pause) s.PlaybackStatus = Windows.Media.MediaPlaybackStatus.Paused;
        });
    }
}

internal sealed class DropWindow : Form
{
    private int _n;

    public DropWindow()
    {
        Text = "Ablage";
        AllowDrop = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(200, 150, 700, 500);
        DragEnter += (_, e) => e.Effect = DragDropEffects.Copy;
        DragDrop += (_, e) => { if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) Text = $"Ablage {++_n} abgelegt"; };
    }
}

internal sealed class SourceWindow : Form
{
    public SourceWindow()
    {
        Text = "Quelle";
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(1000, 150, 500, 300);
        MouseMove += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { Environment.ProcessPath! }), DragDropEffects.Copy);
        };
    }
}

/// <summary>Stellt die Stream-Deck-Software nach: nimmt das Plugin an und merkt sich, was es schickt.</summary>
internal sealed class FakeDeck : IDisposable
{
    private readonly HttpListener _http = new();
    private readonly List<string> _got = new();
    private System.Net.WebSockets.WebSocket? _ws;
    public int Port { get; } = Random.Shared.Next(41000, 48000);

    public FakeDeck()
    {
        _http.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _http.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                var c = await _http.GetContextAsync();
                _ws = (await c.AcceptWebSocketAsync(null)).WebSocket;
                var buf = new byte[1 << 20];
                int n = 0;
                while (true)
                {
                    var r = await _ws.ReceiveAsync(new ArraySegment<byte>(buf, n, buf.Length - n), CancellationToken.None);
                    if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) return;
                    n += r.Count;
                    if (!r.EndOfMessage) continue;
                    lock (_got) _got.Add(Encoding.UTF8.GetString(buf, 0, n));
                    n = 0;
                }
            }
            catch { }
        });
    }

    public void Send(string json) => _ws!.SendAsync(Encoding.UTF8.GetBytes(json), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).Wait(5000);
    public bool Got(string ev, string part) { lock (_got) return _got.Any(m => m.Contains($"\"{ev}\"") && m.Contains(part)); }
    public int Count(string ev) { lock (_got) return _got.Count(m => m.Contains($"\"{ev}\"")); }
    public string All() { lock (_got) return string.Join(" | ", _got.Select(m => m.Length > 200 ? m[..200] : m)); }
    public void Dispose() { try { _http.Close(); } catch { } }
}

/// <summary>Kleiner GitHub-Ersatz auf demselben Rechner.</summary>
internal sealed class UpdateServer : IDisposable
{
    private readonly HttpListener _http = new();
    private readonly byte[] _file;
    private readonly string _sum;
    private bool _served;
    public string Api { get; }

    public UpdateServer(string exe, bool goodChecksum)
    {
        _file = File.ReadAllBytes(exe);
        _sum = goodChecksum ? Convert.ToHexString(SHA256.HashData(_file)) : new string('0', 64);
        int port = Random.Shared.Next(20000, 40000);
        var root = $"http://127.0.0.1:{port}/";
        Api = root + "releases/latest";
        _http.Prefixes.Add(root);
        _http.Start();
        _ = Task.Run(async () =>
        {
            while (_http.IsListening)
            {
                try
                {
                    var c = await _http.GetContextAsync();
                    var path = c.Request.Url!.AbsolutePath;
                    byte[] body;
                    if (path.EndsWith("/latest"))
                        // nach dem Download nichts Neues mehr anbieten, sonst aktualisiert sich die Kopie endlos
                        body = Encoding.UTF8.GetBytes($$"""
                            {"tag_name":"{{(_served ? "v0.0.1" : "v99.0.0")}}","body":"Testversion","assets":[
                              {"name":"SplitDesk.exe","browser_download_url":"{{root}}SplitDesk.exe"},
                              {"name":"SplitDesk.exe.sha256","browser_download_url":"{{root}}sum"}]}
                            """);
                    else if (path.EndsWith("/SplitDesk.exe")) { body = _file; _served = true; }
                    else if (path.EndsWith("/sum")) body = Encoding.ASCII.GetBytes(_sum);
                    else { c.Response.StatusCode = 404; c.Response.Close(); continue; }
                    c.Response.ContentLength64 = body.Length;
                    await c.Response.OutputStream.WriteAsync(body);
                    c.Response.Close();
                }
                catch { }
            }
        });
    }

    public void Dispose() => _http.Close();
}

/// <summary>Windows-Aufrufe.</summary>
internal static class U
{
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; public readonly Rectangle R2 => Rectangle.FromLTRB(L, T, R, B); }
    private delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int a, out RECT r, int size);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT r);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] public static extern IntPtr Foreground();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

    public static void SetCursorPos(Point p) => SetCursorPos(p.X, p.Y);
    public static Rectangle Rect(IntPtr h) { GetWindowRect(h, out var r); return r.R2; }
    public static Rectangle Visible(IntPtr h) => DwmGetWindowAttribute(h, 9, out var r, 16) == 0 ? r.R2 : Rect(h);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetLong(IntPtr h, int i);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    public static bool HasCaption(IntPtr h) => ((long)GetLong(h, -16) & 0xC00000) == 0xC00000;
    public static string Styles(IntPtr h) => $"{(long)GetLong(h, -16):X}/{(long)GetLong(h, -20):X} Besitzer={GetWindow(h, 4)}";
    public static Rectangle Clip() { GetClipCursor(out var r); return r.R2; }
    public static Point Cursor() { GetCursorPos(out var p); return p; }
    public static int Pid(IntPtr h) { GetWindowThreadProcessId(h, out int p); return p; }
    public static string Title(IntPtr h) { var s = new StringBuilder(256); GetWindowText(h, s, 256); return s.ToString(); }
    public static string ClassName(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }

    public static List<IntPtr> TopWindows()
    {
        var l = new List<IntPtr>();
        EnumWindows((h, _) => { l.Add(h); return true; }, IntPtr.Zero);
        return l;
    }

    public static void Keys(params byte[] keys)
    {
        foreach (var k in keys) { keybd_event(k, 0, Ext(k), UIntPtr.Zero); Thread.Sleep(20); }
        foreach (var k in keys.Reverse()) { keybd_event(k, 0, Ext(k) | 2, UIntPtr.Zero); Thread.Sleep(20); }
    }

    private static uint Ext(byte k) => k is >= 0x25 and <= 0x28 or 0x5B ? 1u : 0u;

    public static void Type(string text) { foreach (var c in text.ToUpperInvariant()) { Keys((byte)c); Thread.Sleep(40); } }

    public static void Move(int dx) => mouse_event(1, dx, 0, 0, UIntPtr.Zero);
    public static void Button(bool down) => mouse_event(down ? 2u : 4u, 0, 0, 0, UIntPtr.Zero);

    public static void Click(bool right = false)
    {
        Thread.Sleep(80);
        mouse_event(1, 1, 0, 0, UIntPtr.Zero); // kleine Bewegung, damit die Fenster den Zeiger bemerken
        Thread.Sleep(80);
        mouse_event(right ? 8u : 2u, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(60);
        mouse_event(right ? 16u : 4u, 0, 0, 0, UIntPtr.Zero);
    }

    // Befehlszeile eines Prozesses (um den Wächter von der App zu unterscheiden)
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr p, int cls, IntPtr buf, int size, out int ret);

    public static string CommandLine(Process p)
    {
        var buf = Marshal.AllocHGlobal(8192);
        try
        {
            if (NtQueryInformationProcess(p.Handle, 60 /*ProcessCommandLineInformation*/, buf, 8192, out _) != 0) return "";
            int len = (ushort)Marshal.ReadInt16(buf);
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, 8), len / 2) ?? "";
        }
        catch { return ""; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PosX, PosY, Orientation, FixedOutput;
        public short Color, Duplex, YRes, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, Width, Height, Flags, Frequency, I1, I2, I3, I4, I5, I6, I7, I8;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string? dev, int mode, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettings(ref DEVMODE dm, int flags);

    public static void SetResolution(int w, int h)
    {
        var dm = new DEVMODE { Size = (short)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(null, -1, ref dm)) return;
        dm.Width = w;
        dm.Height = h;
        dm.Fields = 0x80000 | 0x100000;
        Console.WriteLine("Auflösung setzen: " + ChangeDisplaySettings(ref dm, 0));
    }
}
