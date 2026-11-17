using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Programmsymbol: zwei Rechtecke (linke Hälfte blau).</summary>
internal static class AppIcon
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>Liefert jedes Mal eine eigene Kopie, damit Tray und Fenster sich nicht gegenseitig stören.</summary>
    public static Icon Get()
    {
        try
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                using var left = new SolidBrush(Color.FromArgb(76, 160, 255));
                using var right = new SolidBrush(Color.FromArgb(150, 150, 160));
                g.FillRectangle(left, 1, 7, 14, 18);
                g.FillRectangle(right, 17, 7, 14, 18);
            }
            IntPtr h = bmp.GetHicon();
            try
            {
                using var tmp = Icon.FromHandle(h);
                return (Icon)tmp.Clone(); // Kopie besitzt ihr eigenes Handle
            }
            finally
            {
                DestroyIcon(h);
            }
        }
        catch
        {
            return (Icon)SystemIcons.Application.Clone();
        }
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
