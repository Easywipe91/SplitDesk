using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Fehlerbericht: Log, Einstellungen und Systeminfos als ZIP auf den Desktop.</summary>
internal static class Diagnostics
{
    public static string CreateReport(Layout layout)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var zip = Path.Combine(desktop, $"SplitDesk-Fehlerbericht-{DateTime.Now:yyyy-MM-dd_HHmm}.zip");
        if (File.Exists(zip)) File.Delete(zip);

        Log.Flush(); // ausstehende Log-Zeilen mitnehmen
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        AddFile(archive, Path.Combine(AppConfig.Dir, "log.txt"), "log.txt");
        AddFile(archive, AppConfig.FilePath, "config.json");
        AddFile(archive, Path.Combine(AppConfig.Dir, "crashes.txt"), "crashes.txt");

        var info = archive.CreateEntry("systeminfo.txt");
        using (var w = new StreamWriter(info.Open(), Encoding.UTF8))
            w.Write(SystemInfo(layout));

        // Eingebaute Hänger-Messung: was wie lange gedauert hat, wie oft die Oberfläche hing
        var perf = archive.CreateEntry("leistung.txt");
        using (var w = new StreamWriter(perf.Open(), Encoding.UTF8))
            w.Write(Perf.Summary());
        return zip;
    }

    private static void AddFile(ZipArchive archive, string path, string name)
    {
        try
        {
            if (!File.Exists(path)) return;
            // Datei teilen, falls gerade geschrieben wird
            using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = archive.CreateEntry(name).Open();
            src.CopyTo(dst);
        }
        catch { }
    }

    private static string SystemInfo(Layout layout)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"SplitDesk {Application.ProductVersion}");
        sb.AppendLine($"Pfad: {Environment.ProcessPath}");
        sb.AppendLine($"Erstellt: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            // Windows 11 meldet in ProductName weiterhin "Windows 10" – an der Build-Nummer erkennen
            var product = k?.GetValue("ProductName")?.ToString() ?? "Windows";
            if (int.TryParse(k?.GetValue("CurrentBuild")?.ToString(), out int build) && build >= 22000)
                product = product.Replace("Windows 10", "Windows 11");
            sb.AppendLine($"Windows: {product} {k?.GetValue("DisplayVersion")} " +
                          $"(Build {k?.GetValue("CurrentBuild")}.{k?.GetValue("UBR")})");
        }
        catch { sb.AppendLine($"Windows: {Environment.OSVersion}"); }
        sb.AppendLine($".NET: {Environment.Version}");
        sb.AppendLine($"System-DPI: {Native.GetDpiForSystem()}");
        sb.AppendLine();
        sb.AppendLine("Bildschirme:");
        foreach (var s in Screen.AllScreens)
            sb.AppendLine($"  {s.DeviceName}{(s.Primary ? " (Haupt)" : "")}: {s.Bounds}  Arbeitsbereich {s.WorkingArea}");
        sb.AppendLine();
        sb.AppendLine($"Aufteilung: Monitor {layout.Monitor}, Trennlinie x={layout.SplitX}");
        sb.AppendLine($"  links {layout.LeftWork}  rechts {layout.RightWork}  Spiele {layout.GameZone}");
        sb.AppendLine($"  Taskleiste links {layout.TaskbarLeft}  rechts {layout.TaskbarRight}");
        sb.AppendLine($"Windows-Andocken an: {Fx.WindowsSnapEnabled}");
        sb.AppendLine();
        sb.AppendLine("Offene Programmfenster:");
        foreach (var h in Win.AppWindows())
            sb.AppendLine($"  {Win.ExeName(h)} [{Win.ClassName(h)}] {Win.Rect(h)}{(Native.IsIconic(h) ? " minimiert" : "")}");
        return sb.ToString();
    }

    /// <summary>Explorer öffnen und die Datei markieren.</summary>
    public static void ShowInExplorer(string path)
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
    }
}
