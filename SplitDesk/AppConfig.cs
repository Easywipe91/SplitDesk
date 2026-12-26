using System.Text.Json;

namespace SplitDesk;

/// <summary>Einstellungen aus %APPDATA%\SplitDesk\config.json</summary>
internal sealed class AppConfig
{
    /// <summary>Interne Version, für Anpassungen alter Konfigurationen.</summary>
    public int ConfigVersion { get; set; }

    /// <summary>Anteil der linken Hälfte an der Gesamtbreite (0.5 = genau mittig).</summary>
    public double SplitRatio { get; set; } = 0.5;

    /// <summary>"Both", "Left" oder "Right": auf welchen Hälften die eigene Taskleiste sitzt.</summary>
    public string TaskbarSide { get; set; } = "Both";

    /// <summary>Eigene Reihenfolge der Taskleisten-Symbole (per Drag &amp; Drop), Gruppenschlüssel.</summary>
    public List<string> TaskbarOrder { get; set; } = new();

    /// <summary>"Left" oder "Right": auf welcher Hälfte Spiele laufen.</summary>
    public string GameSide { get; set; } = "Left";

    /// <summary>Höhe der eigenen Taskleiste bei 100 % Skalierung.</summary>
    public int TaskbarHeight { get; set; } = 48;

    /// <summary>Transparenz der eigenen Taskleiste in Prozent (0 = deckend, 100 = nur Unschärfe).</summary>
    public int TaskbarTransparency { get; set; } = 50;

    /// <summary>Acrylic-Unschärfe hinter der eigenen Taskleiste.</summary>
    public bool TaskbarBlur { get; set; } = true;

    /// <summary>Fenster groß zeigen, wenn die Maus auf seinem Vorschaubild bleibt.</summary>
    public bool PeekPreview { get; set; } = true;

    /// <summary>Zusätzlich angeheftete Programme (Exe-Pfad oder shell:AppsFolder\AUMID).</summary>
    public List<PinEntry> ExtraPins { get; set; } = new();

    /// <summary>Windows-Pins (Verknüpfungspfade), die in der eigenen Leiste ausgeblendet sind.</summary>
    public List<string> HiddenPins { get; set; } = new();

    /// <summary>Originale Windows-Taskleiste ausblenden.</summary>
    public bool HideWindowsTaskbar { get; set; } = false;

    /// <summary>"Maximieren" füllt nur die eigene Hälfte.</summary>
    public bool InterceptMaximize { get; set; } = true;

    /// <summary>Vollbild (z. B. YouTube, F11) nur auf der Hälfte, auf der das Fenster liegt.</summary>
    public bool HalfFullscreen { get; set; } = true;

    /// <summary>Vollbild auf einer Hälfte nutzt die volle Höhe und verdeckt die eigene Taskleiste.</summary>
    public bool FullscreenOverTaskbar { get; set; } = true;

    /// <summary>Bei Vollbild auf einer Hälfte die andere schwarz schalten, wenn dort kein Fenster ist.</summary>
    public bool BlackoutOtherHalf { get; set; } = true;

    /// <summary>Win+Pfeiltasten docken an die Hälften statt an den ganzen Monitor.</summary>
    public bool WinArrowKeys { get; set; } = true;

    /// <summary>Fenster an den oberen Rand ziehen = auf der Hälfte maximieren (mit Vorschau).</summary>
    public bool DragDock { get; set; } = true;

    /// <summary>
    /// Merkt sich, ob Windows' eigenes Andocken vor SplitDesk an war (wird beim Beenden
    /// bzw. nach einem Absturz beim nächsten Start wiederhergestellt). null = nicht verändert.
    /// </summary>
    public bool? WindowsSnapBefore { get; set; }

    /// <summary>Fensterpositionen nach Standby / Monitor-Aus wiederherstellen.</summary>
    public bool RestoreLayout { get; set; } = true;

    /// <summary>Autostart über geplante Aufgabe mit Adminrechten (schneller, kann auch Admin-Fenster verwalten).</summary>
    public bool FastStart { get; set; }

    /// <summary>CPU/GPU-Auslastung und -Temperatur neben der Uhr (eigene Taskleiste).</summary>
    public bool ShowSysStats { get; set; } = true;

    /// <summary>Zeilen der Systemanzeige (oben/unten): Name + bis zu zwei Werte.</summary>
    public List<StatRow> StatRows { get; set; } = new()
    {
        new StatRow { Name = "CPU", A = "cpu.load", B = "cpu.temp" },
        new StatRow { Name = "GPU", A = "gpu.load", B = "gpu.temp" },
    };

    /// <summary>Form und Farbe des Startknopfs (siehe StartIcon).</summary>
    public int StartIconShape { get; set; }
    public int StartIconColor { get; set; }

    /// <summary>Eigenes Startmenü (Klick auf Start und Win-Taste) statt Windows/Start11.</summary>
    public bool OwnStartMenu { get; set; } = true;

    /// <summary>Angeheftete Programme im eigenen Startmenü (null = beim ersten Öffnen aus der Taskleiste übernehmen).</summary>
    public List<PinEntry>? StartPins { get; set; }

    /// <summary>Programme öffnen sich dort, wo sie zuletzt angedockt waren.</summary>
    public bool RememberPlaces { get; set; } = true;

    /// <summary>Zuletzt genutzter Platz je Programm (Exe → "Left:Full", "Right:ColLeft" …).</summary>
    public Dictionary<string, string> LastPlaces { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Programme, deren Vollbild die volle Höhe braucht (wehren sich sonst, z. B. Edge).</summary>
    public List<string> FullHeightFullscreen { get; set; } = new();

    public static string PlaceKey(bool left, SlotKind kind) => $"{(left ? "Left" : "Right")}:{kind}";

    public static (bool left, SlotKind kind)? ParsePlace(string? place)
    {
        if (string.IsNullOrEmpty(place)) return null;
        var parts = place.Split(':');
        if (parts.Length != 2 || !Enum.TryParse(parts[1], out SlotKind kind)) return null;
        return (!parts[0].Equals("Right", StringComparison.OrdinalIgnoreCase), kind);
    }

    /// <summary>Programme, die sich immer auf einer bestimmten Hälfte öffnen.</summary>
    public List<AppRule> AppRules { get; set; } = new();

    public AppRule? FindRule(string exe) =>
        exe.Length == 0 ? null : AppRules.FirstOrDefault(r => Normalize(r.Exe) == Normalize(exe));

    /// <summary>Gespeicherte Anordnungen (Einstellungen → Szenen).</summary>
    public List<Scene> Scenes { get; set; } = new();

    /// <summary>Version, die nach einem fehlgeschlagenen Update nicht erneut automatisch installiert wird.</summary>
    public string? SkippedVersion { get; set; }

    /// <summary>Neue Versionen automatisch von GitHub laden und installieren.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Akkuanzeige der Razer-Maus im Tray: 0 = aus, 1 = Symbol, 2 = Symbol mit Zahl.</summary>
    public int MouseBatteryStyle { get; set; }

    /// <summary>Schriftgröße der Zahl im Akku in der eigenen Taskleiste (8–16 px).</summary>
    public int MouseBatteryFontSize { get; set; } = 12;

    /// <summary>Hinter der Zahl ein %-Zeichen zeigen.</summary>
    public bool MouseBatteryPercent { get; set; } = true;

    /// <summary>Maus im Spiel auf die Spielhälfte begrenzen.</summary>
    public bool ClipCursorInGames { get; set; } = false;

    /// <summary>Exe-Namen der Spiele, z. B. "eldenring.exe". Mit Strg+Alt+G hinzufügen.</summary>
    public List<string> Games { get; set; } = new();

    /// <summary>Spiele, die über den ganzen Monitor laufen statt auf einer Hälfte (z. B. 32:9).</summary>
    public List<string> FullMonitorGames { get; set; } = new();

    public bool IsFullMonitorGame(string exe) =>
        exe.Length > 0 && FullMonitorGames.Any(g => Normalize(g) == Normalize(exe));

    /// <summary>Programme, deren Maximieren nicht angefasst wird.</summary>
    public List<string> IgnoreMaximize { get; set; } = new();

    public static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SplitDesk");

    public static string FilePath => Path.Combine(Dir, "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    [System.Text.Json.Serialization.JsonIgnore]
    public bool BarOnLeft => !TaskbarSide.Equals("Right", StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool BarOnRight => !TaskbarSide.Equals("Left", StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool GamesOnLeft => !GameSide.Equals("Right", StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string exe)
    {
        var s = exe.Trim().ToLowerInvariant();
        return s.EndsWith(".exe") ? s : s + ".exe";
    }

    public bool IsGame(string exe) =>
        exe.Length > 0 && Games.Any(g => Normalize(g) == Normalize(exe));

    public bool IsIgnored(string exe) =>
        exe.Length > 0 && IgnoreMaximize.Any(g => Normalize(g) == Normalize(exe));

    private static string BackupDir => Path.Combine(Dir, "backup");
    private const int BackupDays = 7;

    public static AppConfig Load()
    {
        bool damaged = false;
        if (File.Exists(FilePath))
        {
            // Datei kurz gesperrt (Virenscanner, zweiter Prozess)? Ein paar Mal versuchen.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Read(FilePath) is { } cfg) return cfg;
                    damaged = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(100);
                }
                catch
                {
                    damaged = true;
                    break;
                }
            }
            // Kaputte Datei aufheben statt überschreiben
            if (damaged) try { File.Copy(FilePath, FilePath + ".kaputt", true); } catch { }

            if (LoadBackup() is { } saved)
            {
                Log.Write("Einstellungen nicht lesbar – letzte Sicherung wiederhergestellt");
                if (damaged) saved.Save();
                return saved;
            }
            // Nur gesperrt, nicht kaputt: mit Standardwerten laufen, aber die Datei nicht überschreiben
            if (!damaged) return new AppConfig { ConfigVersion = 3 };
        }

        var fresh = new AppConfig { ConfigVersion = 3 };
        fresh.Save();
        return fresh;
    }

    private static AppConfig? Read(string path)
    {
        var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), JsonOpts);
        if (cfg == null) return null;
        cfg.LastPlaces = new Dictionary<string, string>(cfg.LastPlaces ?? new(), StringComparer.OrdinalIgnoreCase);
        if (cfg.ConfigVersion < 3)
        {
            // v0.2: Original-Taskleiste und freie Maus als Standard
            if (cfg.ConfigVersion < 2) cfg.HideWindowsTaskbar = cfg.ClipCursorInGames = false;
            // v0.5: Taskleiste standardmäßig auf beiden Hälften
            cfg.TaskbarSide = "Both";
            cfg.ConfigVersion = 3;
            cfg.Save();
        }
        return cfg;
    }

    /// <summary>Neueste lesbare Sicherung (oder null).</summary>
    private static AppConfig? LoadBackup()
    {
        try
        {
            if (!Directory.Exists(BackupDir)) return null;
            foreach (var f in Directory.GetFiles(BackupDir, "config-*.json").OrderByDescending(f => f, StringComparer.Ordinal))
            {
                try { if (Read(f) is { } cfg) return cfg; } catch { }
            }
        }
        catch { }
        return null;
    }

    /// <summary>Tägliche Sicherung der Einstellungen (beim Programmstart); die letzten sieben bleiben erhalten.</summary>
    public void Backup()
    {
        try
        {
            Directory.CreateDirectory(BackupDir);
            WriteSafely(Path.Combine(BackupDir, $"config-{DateTime.Now:yyyy-MM-dd}.json"));
            foreach (var f in Directory.GetFiles(BackupDir, "config-*.json")
                         .OrderByDescending(f => f, StringComparer.Ordinal).Skip(BackupDays))
                File.Delete(f);
        }
        catch (Exception ex) { Log.Write("Sicherung der Einstellungen: " + ex.Message); }
    }

    private static readonly object SaveLock = new();

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            WriteSafely(FilePath);
        }
        catch (Exception ex) { Log.WriteLimited("config-save", "Einstellungen speichern: " + ex.Message); }
    }

    /// <summary>
    /// Erst vollständig in eine Hilfsdatei schreiben, dann austauschen – ein Absturz oder Stromausfall
    /// mittendrin kann die Einstellungen so nicht zerstören.
    /// </summary>
    private void WriteSafely(string path)
    {
        lock (SaveLock)
        {
            var tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, this, JsonOpts);
                fs.Flush(flushToDisk: true);
            }
            try { File.Move(tmp, path, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50); // Zieldatei kurz gesperrt (z. B. Virenscanner) – einmal wiederholen
                File.Move(tmp, path, overwrite: true);
            }
        }
    }

    /// <summary>Als Datei sichern (Export). Wirft bei Fehlern.</summary>
    public void SaveTo(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));

    /// <summary>Gesicherte Einstellungen laden (Import). Null, wenn die Datei keine gültigen Einstellungen enthält.</summary>
    public static AppConfig? LoadFrom(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                   {
                       CommentHandling = JsonCommentHandling.Skip,
                       AllowTrailingCommas = true,
                   }))
            {
                // Plausibilität: muss ein Objekt mit typischen SplitDesk-Feldern sein
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.EnumerateObject().Any(p => p.NameEquals("SplitRatio") || p.NameEquals("Games")))
                    return null;
            }
            var cfg = JsonSerializer.Deserialize<AppConfig>(text, JsonOpts);
            if (cfg == null) return null;
            cfg.ConfigVersion = Math.Max(cfg.ConfigVersion, 3);
            cfg.LastPlaces = new Dictionary<string, string>(cfg.LastPlaces ?? new(), StringComparer.OrdinalIgnoreCase);
            return cfg;
        }
        catch
        {
            return null;
        }
    }
}

internal sealed class PinEntry
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>Ein Programm öffnet sich immer auf dieser Hälfte.</summary>
internal sealed class AppRule
{
    public string Exe { get; set; } = "";

    /// <summary>"Left" oder "Right".</summary>
    public string Side { get; set; } = "Left";

    /// <summary>"Full" (ganze Hälfte), "ColLeft" oder "ColRight" (Spalte der Hälfte).</summary>
    public string Slot { get; set; } = "Full";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool OnLeft => !Side.Equals("Right", StringComparison.OrdinalIgnoreCase);

    [System.Text.Json.Serialization.JsonIgnore]
    public SlotKind Kind => Enum.TryParse(Slot, out SlotKind k) ? k : SlotKind.Full;
}

/// <summary>Eine Zeile der Systemanzeige. Werte: cpu.load, cpu.temp, gpu.load, gpu.temp, ram.load, hw:&lt;HWiNFO-Name&gt; oder leer.</summary>
public sealed class StatRow
{
    public string Name { get; set; } = "";
    public string A { get; set; } = "";
    public string B { get; set; } = "";
}
