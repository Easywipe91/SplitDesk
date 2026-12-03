namespace SplitDesk;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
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

        bool background = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

        bool updated = args.Any(a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));
        bool recovered = args.Any(a => a.Equals("--recovered", StringComparison.OrdinalIgnoreCase));
        string? rolledBack = args.FirstOrDefault(a => a.StartsWith("--rolledback=", StringComparison.OrdinalIgnoreCase))
            ?.Split('=', 2)[1];
        bool waitForOld = updated || recovered || rolledBack != null;

        using var mutex = new Mutex(true, "SplitDesk_SingleInstance", out bool isNew);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "SplitDesk_ShowSettings");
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
            MessageBox.Show(e.Exception.ToString(), "SplitDesk – Fehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Application.Exit();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Guardian.CrashHappened = true;
            Log.Write("Absturz: " + e.ExceptionObject);
            app?.Cleanup();
        };

        try
        {
            Log.Write($"Start v{Application.ProductVersion}" +
                      (updated ? " (nach Update)" : recovered ? " (nach Absturz neu gestartet)" : rolledBack != null ? " (Update zurückgerollt)" : ""));

            // Frisch installiertes Update startet wiederholt nicht sauber? Dann zurück.
            if (Updater.CheckPendingOnStartup()) return;

            Guardian.BeginSession();
            app = new TrayApp(showSettings: !background, showSignal, updated, recovered, rolledBack);
            Application.Run(app);
        }
        catch (Exception ex)
        {
            Guardian.CrashHappened = true;
            Log.Write("Fehler beim Start: " + ex);
            MessageBox.Show("SplitDesk konnte nicht starten:\n\n" + ex.Message +
                            "\n\nDetails stehen in %APPDATA%\\SplitDesk\\log.txt", "SplitDesk",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            app?.Cleanup();
        }
    }
}
