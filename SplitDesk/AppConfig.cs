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

    /// <summary>Eigene Reihenfolge der Taskleisten-Symbole (per Drag & Drop), Gruppenschlüssel.</summary>
    public List<string> TaskbarOrder { get; set; } = new();

    /// <summary>"Left" oder "Right": auf welcher Hälfte Spiele laufen.</summary>
    public string GameSide { get; set; } = "Left";

    /// <summary>Höhe der eigenen Taskleiste bei 100 % Skalierung.</summary>
    public int TaskbarHeight { get; set; } = 48;

    /// <summary>Transparenz der eigenen Taskleiste in Prozent (0 = deckend, 100 = nur Unschärfe).</summary>
    public int TaskbarTransparency { get; set; } = 50;

    /// <summary>Acrylic-Unschärfe hinter der eigenen Taskleiste.</summary>
    public bool TaskbarBlur { get; set; } = true;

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

    /// <summary>Neue Versionen automatisch von GitHub laden und installieren.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Maus im Spiel auf die Spielhälfte begrenzen.</summary>
    public bool ClipCursorInGames { get; set; } = false;

    /// <summary>Exe-Namen der Spiele, z. B. "eldenring.exe". Mit Strg+Alt+G hinzufügen.</summary>
    public List<string> Games { get; set; } = new();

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

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), JsonOpts);
                if (cfg != null)
                {
                    if (cfg.ConfigVersion is >= 2 and < 3)
                    {
                        // v0.5: Taskleiste standardmäßig auf beiden Hälften
                        cfg.TaskbarSide = "Both";
                        cfg.ConfigVersion = 3;
                        cfg.Save();
                    }
                    if (cfg.ConfigVersion < 2)
                    {
                        // v0.2: Original-Taskleiste und freie Maus als Standard
                        cfg.HideWindowsTaskbar = false;
                        cfg.ClipCursorInGames = false;
                        cfg.TaskbarSide = "Both";
                        cfg.ConfigVersion = 3;
                        cfg.Save();
                    }
                    return cfg;
                }
            }
        }
        catch
        {
            // Kaputte Datei sichern statt überschreiben
            try { File.Copy(FilePath, FilePath + ".kaputt", true); } catch { }
        }

        var fresh = new AppConfig { ConfigVersion = 3 };
        fresh.Save();
        return fresh;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch { /* best effort */ }
    }
}

internal sealed class PinEntry
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
}
