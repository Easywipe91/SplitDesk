using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace SplitDesk;

/// <summary>
/// Stream-Deck-Plugin: steckt fertig in der SplitDesk.exe und wird in den Plugin-Ordner der Stream-Deck-Software kopiert.
/// Danach hält SplitDesk es bei jedem Start selbst aktuell.
/// </summary>
internal static class DeckPlugin
{
    private const string Folder = "com.easywipe91.splitdesk.sdPlugin", ExeName = "SplitDeskDeck.exe", Prefix = "deck/";

    private static string DeckDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Elgato", "StreamDeck");
    private static string PluginDir => Path.Combine(DeckDir, "Plugins", Folder);
    private static string PathFile => Path.Combine(AppConfig.Dir, "exe.txt");

    public static bool SoftwareFound => Directory.Exists(DeckDir);
    public static bool Installed => File.Exists(Path.Combine(PluginDir, "manifest.json"));

    private static string Version => Updater.Current.ToString(3) + ".0";

    private static string? InstalledVersion()
    {
        try { return (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(PluginDir, "manifest.json")))?["Version"]; }
        catch { return null; }
    }

    /// <summary>Beim Start: Plugin auf den Stand dieser Version bringen und ihm sagen, wo SplitDesk liegt.</summary>
    public static void Refresh()
    {
        try
        {
            if (!Installed) return;
            WritePath();
            if (InstalledVersion() == Version) return;
            Install();
        }
        catch (Exception ex) { Log.Write("Stream-Deck-Plugin aktualisieren: " + ex.Message); }
    }

    private static void WritePath()
    {
        var exe = Environment.ProcessPath ?? "";
        if (File.Exists(PathFile) && File.ReadAllText(PathFile) == exe) return;
        Directory.CreateDirectory(AppConfig.Dir);
        File.WriteAllText(PathFile, exe);
    }

    /// <summary>Plugin installieren oder ersetzen. Gibt true zurück, wenn Stream Deck dafür neu starten muss.</summary>
    public static bool Install()
    {
        var asm = Assembly.GetExecutingAssembly();
        var files = asm.GetManifestResourceNames().Where(n => n.StartsWith(Prefix)).ToList();
        if (!files.Contains(Prefix + ExeName)) throw new InvalidOperationException(L.T("Plugin fehlt in dieser Version", "Plugin is missing in this build"));

        bool isNew = !Installed;
        // manifest.json zuletzt: Stream Deck soll nie ein neues Manifest mit alten Dateien sehen
        foreach (var name in files.OrderBy(n => n.EndsWith("manifest.json")))
        {
            var target = Path.Combine(PluginDir, name[Prefix.Length..].Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var ms = new MemoryStream();
            using (var src = asm.GetManifestResourceStream(name)!) src.CopyTo(ms);
            var data = ms.ToArray();
            if (name.EndsWith("manifest.json"))
                data = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(data).Replace("0.0.0.0", Version));
            if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(data)) continue;

            if (name.EndsWith(".exe") && File.Exists(target))
            {
                // Eine laufende .exe lässt sich umbenennen. Das alte Plugin merkt das und beendet sich, Stream Deck startet das neue.
                var old = target + ".old";
                try { File.Delete(old); } catch { old = target + "." + Environment.TickCount64 + ".old"; }
                File.Move(target, old);
            }
            File.WriteAllBytes(target, data);
        }
        WritePath();
        Log.Write($"Stream-Deck-Plugin {Version} {(isNew ? "installiert" : "aktualisiert")}");
        if (!isNew) return false;
        var running = Process.GetProcessesByName("StreamDeck");
        foreach (var p in running) p.Dispose();
        return running.Length > 0;
    }

    /// <summary>Bei der Deinstallation von SplitDesk: Plugin entfernen.</summary>
    public static void Remove()
    {
        try
        {
            if (!Directory.Exists(PluginDir)) return;
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
                p.Dispose();
            }
            Directory.Delete(PluginDir, true);
        }
        catch (Exception ex) { Log.Write("Stream-Deck-Plugin entfernen: " + ex.Message); }
    }
}
