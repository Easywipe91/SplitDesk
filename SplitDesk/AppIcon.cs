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

/// <summary>Eintrag unter HKCU\...\Run, startet SplitDesk im Hintergrund.</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "SplitDesk";

    private static string Command => $"\"{Environment.ProcessPath}\" --background";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) != null;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled) key.SetValue(Name, Command);
        else key.DeleteValue(Name, false);
    }

    /// <summary>Alte Einträge (ohne --background oder mit altem Pfad) aktualisieren.</summary>
    public static void Repair()
    {
        if (!IsEnabled) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (key.GetValue(Name) as string != Command) key.SetValue(Name, Command);
    }
}
