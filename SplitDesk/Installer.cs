using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Abgleich mit dem Installer-Eintrag unter "Apps" (nach Auto-Updates stimmt sonst die Version nicht).</summary>
internal static class Installer
{
    public const string UninstallKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7A3C2B1E-5D4F-4E8A-9B6C-2F1D3E4A5B6C}_is1";

    public static void SyncVersion()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true);
            if (key == null) return; // portable Nutzung
            var v = Updater.Current.ToString(3);
            if (key.GetValue("DisplayVersion") as string != v) key.SetValue("DisplayVersion", v);
        }
        catch { }
    }
}
