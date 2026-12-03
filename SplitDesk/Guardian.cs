using System.Diagnostics;
using System.Text.Json;

namespace SplitDesk;

/// <summary>
/// Absturzwächter: Ein kleiner zweiter Prozess ("--watchdog") wartet, bis SplitDesk endet.
/// War das kein sauberes Beenden, stellt er Taskleiste, Windows-Andocken und Maus wieder her,
/// rollt ein frisch installiertes Update zurück und startet SplitDesk neu (höchstens 3× in 10 Minuten).
/// </summary>
internal static class Guardian
{
    private sealed class Session
    {
        public int Pid { get; set; }
        public bool Clean { get; set; }
        public DateTime Started { get; set; }
    }

    private static string SessionFile => Path.Combine(AppConfig.Dir, "session.json");
    private static string CrashFile => Path.Combine(AppConfig.Dir, "crashes.txt");
    private static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;

    /// <summary>Gesetzt, sobald ein Fehler das Programm beendet – dann gilt das Ende nie als sauber.</summary>
    public static bool CrashHappened { get; set; }

    /// <summary>Beim Start: Sitzung als "läuft" markieren und den Wächter starten.</summary>
    public static void BeginSession()
    {
        Write(new Session { Pid = Environment.ProcessId, Clean = false, Started = DateTime.UtcNow });
        try
        {
            Process.Start(new ProcessStartInfo(ExePath, $"--watchdog {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            Log.Write("Wächter konnte nicht starten: " + ex.Message);
        }
    }

    /// <summary>Gewolltes Beenden (Menü, Update, Abmelden) – der Wächter greift dann nicht ein.</summary>
    public static void MarkClean()
    {
        if (CrashHappened) return;
        var s = Read();
        if (s == null || s.Pid != Environment.ProcessId) return;
        s.Clean = true;
        Write(s);
    }

    /// <summary>Läuft im Wächter-Prozess.</summary>
    public static void RunWatchdog(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.WaitForExit();
        }
        catch { /* schon beendet */ }

        Thread.Sleep(500);
        var s = Read();
        if (s == null || s.Pid != pid || s.Clean) return;

        Log.Write("Wächter: SplitDesk wurde unerwartet beendet – stelle Windows wieder her");
        RestoreSystem();

        // Frisch installiertes Update? Dann zurück zur vorherigen Version.
        if (Updater.RollbackIfPending()) return;

        if (RecordCrashAndCheckLoop())
        {
            Log.Write("Wächter: zu viele Abstürze kurz hintereinander – kein automatischer Neustart");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(ExePath, "--background --recovered") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log.Write("Wächter: Neustart fehlgeschlagen: " + ex.Message);
        }
    }

    /// <summary>Was SplitDesk am System verändert, zurücksetzen.</summary>
    private static void RestoreSystem()
    {
        try { Native.ClipCursorNone(IntPtr.Zero); } catch { }
        try
        {
            var cfg = AppConfig.Load();
            if (cfg.HideWindowsTaskbar) TaskbarHider.EmergencyRestore();
            if (cfg.WindowsSnapBefore is { } before)
            {
                Fx.WindowsSnapEnabled = before;
                cfg.WindowsSnapBefore = null;
                cfg.Save();
            }
        }
        catch (Exception ex)
        {
            Log.Write("Wächter: Wiederherstellen fehlgeschlagen: " + ex.Message);
        }
    }

    /// <summary>Absturz merken; true, wenn es schon 3 in den letzten 10 Minuten waren.</summary>
    private static bool RecordCrashAndCheckLoop()
    {
        try
        {
            var now = DateTime.UtcNow;
            var times = File.Exists(CrashFile)
                ? File.ReadAllLines(CrashFile).Select(l => DateTime.TryParse(l, null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue)
                    .Where(t => (now - t).TotalMinutes < 10).ToList()
                : new List<DateTime>();
            times.Add(now);
            File.WriteAllLines(CrashFile, times.Select(t => t.ToString("o")));
            return times.Count > 3;
        }
        catch
        {
            return false;
        }
    }

    private static Session? Read()
    {
        try
        {
            return File.Exists(SessionFile) ? JsonSerializer.Deserialize<Session>(File.ReadAllText(SessionFile)) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void Write(Session s)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.WriteAllText(SessionFile, JsonSerializer.Serialize(s));
        }
        catch { }
    }
}
