using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Programmsymbol: zwei Rechtecke (linke Hälfte blau).</summary>
internal static class AppIcon
{
    /// <summary>
    /// Programmsymbol aus der eingebetteten .ico (alle Größen). Liefert jedes Mal eine eigene Kopie,
    /// damit Tray und Fenster sich nicht gegenseitig stören. Ohne Größe: alle Größen (für Fenster).
    /// </summary>
    public static Icon Get(int size = 0)
    {
        try
        {
            using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("SplitDesk.ico");
            if (stream != null)
                return size > 0 ? new Icon(stream, size, size) : new Icon(stream);
        }
        catch (Exception ex)
        {
            Log.Write("Programmsymbol: " + ex.Message);
        }
        return (Icon)SystemIcons.Application.Clone();
    }

    /// <summary>Symbol als Bitmap (z. B. für Menüs).</summary>
    public static Bitmap AsBitmap(int size)
    {
        using var ico = Get(size);
        return ico.ToBitmap();
    }
}

/// <summary>
/// Autostart: normal über HKCU\...\Run, oder – „Schneller Start“ – über eine geplante Aufgabe
/// bei Anmeldung mit höchsten Rechten (startet ohne die Autostart-Verzögerung von Windows).
/// </summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "SplitDesk";
    public const string TaskName = "SplitDesk";

    private static string Command => $"\"{Environment.ProcessPath}\" --background";

    private static bool RunKeyPresent
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) != null;
        }
    }

    /// <summary>Schneller Start eingerichtet (laut Einstellungen).</summary>
    public static bool FastStart => AppConfig.Load().FastStart;

    public static bool IsEnabled => RunKeyPresent || FastStart;

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled)
        {
            if (!FastStart) key.SetValue(Name, Command);
        }
        else
        {
            key.DeleteValue(Name, false);
            if (FastStart) SetFast(false, keepAutostart: false);
        }
    }

    /// <summary>Alte Einträge aktualisieren; bei schnellem Start keinen doppelten Run-Eintrag.</summary>
    public static void Repair()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (FastStart)
        {
            key.DeleteValue(Name, false);
            return;
        }
        if (key.GetValue(Name) == null) return;
        if (key.GetValue(Name) as string != Command) key.SetValue(Name, Command);
    }

    /// <summary>Schnellen Start ein-/ausschalten (fragt einmal nach Adminrechten). true = geklappt.</summary>
    public static bool SetFast(bool on, bool keepAutostart = true)
    {
        bool ok = on
            ? RunElevated($"--install-task \"{System.Security.Principal.WindowsIdentity.GetCurrent().Name}\"")
            : RunElevated("--remove-task");
        if (!ok) return false;
        var cfg = AppConfig.Load();
        cfg.FastStart = on;
        cfg.Save();
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (on) key.DeleteValue(Name, false);
        else if (keepAutostart) key.SetValue(Name, Command);
        return true;
    }

    /// <summary>SplitDesk kurz mit Adminrechten starten (Windows fragt nach), um die Aufgabe anzulegen/zu löschen.</summary>
    private static bool RunElevated(string args)
    {
        try
        {
            if (Environment.IsPrivilegedProcess)
                return args.StartsWith("--install-task")
                    ? InstallTask(System.Security.Principal.WindowsIdentity.GetCurrent().Name)
                    : RemoveTask();
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, args)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            if (p == null) return false;
            p.WaitForExit(30000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log.Write("Schneller Start: " + ex.Message); // z. B. Admin-Abfrage abgelehnt
            return false;
        }
    }

    /// <summary>Läuft mit Adminrechten: geplante Aufgabe „bei Anmeldung, höchste Rechte“ anlegen.</summary>
    public static bool InstallTask(string user)
    {
        string exe = System.Security.SecurityElement.Escape(Environment.ProcessPath!)!;
        string u = System.Security.SecurityElement.Escape(user)!;
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>SplitDesk schnell und mit Adminrechten starten</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{u}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{u}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>"{exe}"</Command><Arguments>--background</Arguments></Exec></Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), "SplitDesk-task.xml");
        try
        {
            File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
            int code = Schtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F");
            Log.Write($"Schneller Start: Aufgabe anlegen → {code}");
            return code == 0;
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    /// <summary>Läuft mit Adminrechten: geplante Aufgabe löschen.</summary>
    public static bool RemoveTask()
    {
        int code = Schtasks($"/Delete /TN \"{TaskName}\" /F");
        Log.Write($"Schneller Start: Aufgabe löschen → {code}");
        return code == 0 || code == 1; // 1 = gab es nicht
    }

    private static int Schtasks(string args)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        p.WaitForExit(15000);
        return p.HasExited ? p.ExitCode : -1;
    }
}
