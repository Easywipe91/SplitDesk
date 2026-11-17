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
            return;
        }

        bool background = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(true, "SplitDesk_SingleInstance", out bool isNew);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "SplitDesk_ShowSettings");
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
            app?.Cleanup();
            MessageBox.Show(e.Exception.ToString(), "SplitDesk – Fehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Application.Exit();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => app?.Cleanup();

        try
        {
            app = new TrayApp(showSettings: !background, showSignal);
            Application.Run(app);
        }
        finally
        {
            app?.Cleanup();
        }
    }
}
