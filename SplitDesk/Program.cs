using System.Security.AccessControl;
using System.Security.Principal;

namespace SplitDesk;

internal static class Program
{
    /// <summary>
    /// Automatischer Test auf dem Build-Server (tests/SmokeTest): eingespielte Tasten gelten wie echte,
    /// und die Leiste schreibt ihre Positionen ins Log.
    /// </summary>
    public static readonly bool TestMode = Environment.GetEnvironmentVariable("SPLITDESK_TEST") == "1";

    public const string ExitSignalName = "SplitDesk_Exit";
    private const string MutexName = "SplitDesk_SingleInstance";

    // Läuft SplitDesk mit Adminrechten (schneller Start), dürfte ein normal gestarteter Prozess desselben
    // Benutzers (Doppelklick, Installer) sonst nicht auf diese Objekte zugreifen – daher ausdrücklich erlauben.

    private static Mutex CreateMutex(bool owned, out bool isNew)
    {
        var sec = new MutexSecurity();
        sec.AddAccessRule(new MutexAccessRule(WindowsIdentity.GetCurrent().User!, MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(owned, MutexName, out isNew, sec);
    }

    public static EventWaitHandle CreateSignal(string name)
    {
        var sec = new EventWaitHandleSecurity();
        sec.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, sec);
    }

    private static void Uninstall()
    {
        Quit();

        try
        {
            var cfg = AppConfig.Load();
            if (cfg.WindowsSnapBefore is { } snap) Fx.WindowsSnapEnabled = snap;
            if (cfg.HideWindowsTaskbar) TaskbarHider.EmergencyRestore();
        }
        catch { }
        DeckPlugin.Remove();
        try { Autostart.Set(false); } catch { } // entfernt auch die geplante Aufgabe (fragt nach Adminrechten)
    }

    private static void Quit()
    {
        try
        {
            using (var exit = CreateSignal(ExitSignalName))
                exit.Set();
            using var m = CreateMutex(false, out _);
            try { if (m.WaitOne(10000)) m.ReleaseMutex(); }
            catch (AbandonedMutexException) { }
        }
        catch { }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        // Log schreibt im Hintergrund – beim Beenden alles Ausstehende noch auf die Platte bringen
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Log.Flush();

        // Absturzwächter (zweiter, unsichtbarer Prozess)
        int wi = Array.FindIndex(args, a => a.Equals("--watchdog", StringComparison.OrdinalIgnoreCase));
        if (wi >= 0)
        {
            if (wi + 1 < args.Length && int.TryParse(args[wi + 1], out int pid)) Guardian.RunWatchdog(pid);
            return;
        }

        // Notfall: Taskleiste zurückholen, falls SplitDesk abgestürzt ist
        if (args.Any(a => a.Equals("--restore", StringComparison.OrdinalIgnoreCase)))
        {
            TaskbarHider.EmergencyRestore();
            Fx.WindowsSnapEnabled = true;
            return;
        }

        // Deinstallation: laufende Instanz beenden, Windows-Einstellungen zurücksetzen, Autostart entfernen
        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            Uninstall();
            return;
        }

        // Schneller Start: läuft mit Adminrechten (von den Einstellungen gestartet)
        int ti = Array.FindIndex(args, a => a.Equals("--install-task", StringComparison.OrdinalIgnoreCase));
        if (ti >= 0)
        {
            Environment.ExitCode = Autostart.InstallTask(ti + 1 < args.Length ? args[ti + 1] : Environment.UserDomainName + "\\" + Environment.UserName) ? 0 : 1;
            return;
        }
        if (args.Any(a => a.Equals("--remove-task", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Autostart.RemoveTask() ? 0 : 1;
            return;
        }

        // Installer-Update: laufende Instanz sauber beenden
        if (args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase)))
        {
            Quit();
            return;
        }

        // Szene aufrufen oder speichern (Verknüpfungen, Streamer.bot …): an die laufende Instanz weitergeben
        string? ValueOf(string name)
        {
            int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        if (ValueOf("--scene") is { } applyScene)
        {
            Environment.ExitCode = ScenePipe.Send("apply", applyScene) ? 0 : 1;
            return;
        }
        if (ValueOf("--save-scene") is { } saveScene)
        {
            Environment.ExitCode = ScenePipe.Send("save", saveScene) ? 0 : 1;
            return;
        }
        if (args.Any(a => a.Equals("--install-streamdeck", StringComparison.OrdinalIgnoreCase)))
        {
            try { DeckPlugin.Install(); }
            catch (Exception ex) { Log.Write("Stream-Deck-Plugin: " + ex.Message); Environment.ExitCode = 1; }
            return;
        }

        bool background = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

        bool updated = args.Any(a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));
        bool recovered = args.Any(a => a.Equals("--recovered", StringComparison.OrdinalIgnoreCase));
        string? rolledBack = args.FirstOrDefault(a => a.StartsWith("--rolledback=", StringComparison.OrdinalIgnoreCase))
            ?.Split('=', 2)[1];
        bool waitForOld = updated || recovered || rolledBack != null;

        using var mutex = CreateMutex(true, out bool isNew);
        using var showSignal = CreateSignal("SplitDesk_ShowSettings");
        if (!isNew && waitForOld)
        {
            // Nach Update/Neustart: warten, bis sich die vorherige Instanz beendet hat
            try { isNew = mutex.WaitOne(20000); }
            catch (AbandonedMutexException) { isNew = true; }
        }
        if (!isNew)
        {
            // Läuft schon: dort die Einstellungen öffnen
            if (!background) showSignal.Set();
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        TrayApp? app = null;

        Application.ThreadException += (_, e) =>
        {
            Guardian.CrashHappened = true;
            Log.Write("Fehler (UI): " + e.Exception);
            app?.Cleanup();
            MessageBox.Show(e.Exception.ToString(), L.T("SplitDesk – Fehler", "SplitDesk – Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            Application.Exit();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Guardian.CrashHappened = true;
            Log.Write("Absturz: " + e.ExceptionObject);
            app?.Cleanup();
            Log.Flush();
        };

        try
        {
            Log.Write($"Start v{Application.ProductVersion}" +
                      (updated ? " (nach Update)" : recovered ? " (nach Absturz neu gestartet)" : rolledBack != null ? " (Update zurückgerollt)" : ""));

            // Frisch installiertes Update startet wiederholt nicht sauber? Dann zurück.
            if (Updater.CheckPendingOnStartup()) return;
            Installer.SyncVersion();

            Guardian.BeginSession();
            app = new TrayApp(showSettings: !background, showSignal, updated, recovered, rolledBack);
            Application.Run(app);
        }
        catch (Exception ex)
        {
            Guardian.CrashHappened = true;
            Log.Write("Fehler beim Start: " + ex);
            MessageBox.Show(L.T("SplitDesk konnte nicht starten:\n\n", "SplitDesk could not start:\n\n") + ex.Message +
                            L.T("\n\nDetails stehen in %APPDATA%\\SplitDesk\\log.txt", "\n\nDetails in %APPDATA%\\SplitDesk\\log.txt"), "SplitDesk",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            app?.Cleanup();
        }
    }
}
