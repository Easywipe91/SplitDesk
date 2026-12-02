namespace SplitDesk;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Notfall: Taskleiste zurückholen, falls SplitDesk abgestürzt ist
        if (args.Any(a => a.Equals("--restore", StringComparison.OrdinalIgnoreCase)))
        {
            TaskbarHider.EmergencyRestore();
            Fx.WindowsSnapEnabled = true;
            return;
        }

        bool background = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

        bool updated = args.Any(a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(true, "SplitDesk_SingleInstance", out bool isNew);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "SplitDesk_ShowSettings");
        if (!isNew && updated)
        {
            // Nach einem Update: warten, bis sich die alte Version beendet hat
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
            Log.Write("Fehler (UI): " + e.Exception);
            app?.Cleanup();
            MessageBox.Show(e.Exception.ToString(), "SplitDesk – Fehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Application.Exit();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Write("Absturz: " + e.ExceptionObject);
            app?.Cleanup();
        };

        try
        {
            Log.Write($"Start v{Application.ProductVersion}");
            Updater.CleanupOld();
            app = new TrayApp(showSettings: !background, showSignal, updated);
            Application.Run(app);
        }
        catch (Exception ex)
        {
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
