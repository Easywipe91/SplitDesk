using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace SplitDesk;

/// <summary>
/// Automatische Updates über GitHub-Releases (Easywipe91/SplitDesk).
/// Die laufende .exe wird umbenannt, die neue an ihre Stelle gelegt und neu gestartet.
/// </summary>
internal static class Updater
{
    private static readonly string LatestApi = TestApi() ?? "https://api.github.com/repos/Easywipe91/SplitDesk/releases/latest";

    /// <summary>Nur im automatischen Test: Update-Server auf demselben Rechner (nie eine fremde Adresse).</summary>
    private static string? TestApi() =>
        Program.TestMode && Environment.GetEnvironmentVariable("SPLITDESK_TEST_API") is { } u
        && u.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) ? u : null;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    internal sealed record Release(Version Version, string Tag, string DownloadUrl, string Notes, string? ChecksumUrl);

    /// <summary>Merker für ein frisch installiertes, noch nicht bestätigtes Update.</summary>
    private sealed class PendingUpdate
    {
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        public int Starts { get; set; }
    }

    private static string PendingFile => Path.Combine(AppConfig.Dir, "update.json");

    public static Version Current
    {
        get
        {
            var v = Application.ProductVersion.Split('+')[0];
            return Version.TryParse(v, out var parsed) ? parsed : new Version(0, 0);
        }
    }

    private static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;

    /// <summary>Neuestes Release, oder null bei Fehler.</summary>
    public static async Task<Release?> CheckAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApi);
            req.Headers.UserAgent.ParseAdd("SplitDesk-Updater");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Write($"Update-Prüfung: HTTP {(int)resp.StatusCode}");
                return null;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;

            string? url = null, sumUrl = null;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString();
                if (string.Equals(name, "SplitDesk.exe", StringComparison.OrdinalIgnoreCase))
                    url = asset.GetProperty("browser_download_url").GetString();
                else if (string.Equals(name, "SplitDesk.exe.sha256", StringComparison.OrdinalIgnoreCase))
                    sumUrl = asset.GetProperty("browser_download_url").GetString();
            }
            if (url == null) return null;
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new Release(version, tag, url, notes, sumUrl);
        }
        catch (Exception ex)
        {
            Log.Write("Update-Prüfung: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Änderungen aller Versionen nach <paramref name="from"/> bis einschließlich <paramref name="to"/>,
    /// neueste zuerst (aus den Release-Texten, ohne technische Zusatzzeilen).
    /// </summary>
    public static async Task<string?> NotesBetweenAsync(Version from, Version to)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApi.Replace("/latest", "?per_page=30"));
            req.Headers.UserAgent.ParseAdd("SplitDesk-Updater");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

            var parts = new List<(Version v, string text)>();
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                var tag = rel.GetProperty("tag_name").GetString() ?? "";
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v) || v <= from || v > to) continue;
                var body = rel.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
                parts.Add((v, $"Version {v.ToString(3)}{Environment.NewLine}{CleanNotes(body)}"));
            }
            if (parts.Count == 0) return null;
            return string.Join(Environment.NewLine + Environment.NewLine,
                parts.OrderByDescending(p => p.v).Select(p => p.text));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Technische Zeilen (Co-Autor, Sitzungslink) aus dem Release-Text entfernen.</summary>
    private static string CleanNotes(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n')
            .Where(l => !l.StartsWith("Co-Authored-By:", StringComparison.OrdinalIgnoreCase)
                        && !l.StartsWith("Claude-Session:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.TrimEnd());
        return string.Join(Environment.NewLine, lines).Trim();
    }

    /// <summary>Datei, in der die neuen Änderungen für den Neustart liegen.</summary>
    public static string WhatsNewFile => Path.Combine(AppConfig.Dir, "whatsnew.txt");

    /// <summary>Lädt die neue .exe neben die laufende (SplitDesk.new.exe).</summary>
    public static async Task<string?> DownloadAsync(Release release, Action<int>? progress = null)
    {
        var target = Path.Combine(Path.GetDirectoryName(ExePath)!, "SplitDesk.new.exe");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
            req.Headers.UserAgent.ParseAdd("SplitDesk-Updater");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0, done = 0;
            using (var stall = new CancellationTokenSource())
            await using (var src = await resp.Content.ReadAsStreamAsync())
            await using (var file = File.Create(target))
            {
                var buffer = new byte[128 * 1024];
                int last = -1;
                while (true)
                {
                    stall.CancelAfter(TimeSpan.FromSeconds(30)); // 30 s ohne Daten → abbrechen statt ewig hängen
                    int n = await src.ReadAsync(buffer, stall.Token);
                    if (n == 0) break;
                    await file.WriteAsync(buffer.AsMemory(0, n));
                    done += n;
                    int percent = total > 0 ? (int)(done * 100 / total) : 0;
                    if (percent != last) progress?.Invoke(last = percent);
                }
            }
            if (total > 0 && done != total) throw new InvalidDataException("Download unvollständig");

            // Plausibilitätsprüfung: Windows-Programm ("MZ") und nicht winzig
            var info = new FileInfo(target);
            using (var fs = File.OpenRead(target))
            {
                if (info.Length < 200_000 || fs.ReadByte() != 'M' || fs.ReadByte() != 'Z')
                    throw new InvalidDataException("Download ist keine gültige .exe");
            }

            // Prüfsumme aus dem Release vergleichen (ältere Releases haben keine)
            if (release.ChecksumUrl != null)
            {
                using var sumReq = new HttpRequestMessage(HttpMethod.Get, release.ChecksumUrl);
                sumReq.Headers.UserAgent.ParseAdd("SplitDesk-Updater");
                using var sumResp = await Http.SendAsync(sumReq);
                sumResp.EnsureSuccessStatusCode();
                var expected = (await sumResp.Content.ReadAsStringAsync()).Trim().Split(' ', '\t')[0];
                string actual;
                using (var fs = File.OpenRead(target))
                    actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(L.T("Prüfsumme stimmt nicht – Download beschädigt", "Checksum mismatch – download corrupted"));
            }
            else
            {
                Log.Write("Update: keine Prüfsumme im Release, nur Grundprüfung");
            }
            return target;
        }
        catch (Exception ex)
        {
            Log.Write("Update-Download: " + ex.Message);
            try { File.Delete(target); } catch { }
            return null;
        }
    }

    /// <summary>Neue .exe einsetzen und neu starten. Danach muss sich diese Instanz beenden.</summary>
    public static bool Install(string newExe, Version newVersion)
    {
        var cur = ExePath;
        var old = cur + ".old";
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(cur, old);          // laufende .exe darf umbenannt werden
            File.Move(newExe, cur);
            // Merken: Update noch nicht bestätigt – stürzt die neue Version ab, geht es zurück
            WritePending(new PendingUpdate { From = Current.ToString(3), To = newVersion.ToString(3) });
            Process.Start(new ProcessStartInfo(cur, "--background --updated") { UseShellExecute = false });
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Update-Installation: " + ex.Message);
            // Zurückrollen, falls schon umbenannt
            try { if (!File.Exists(cur) && File.Exists(old)) File.Move(old, cur); } catch { }
            return false;
        }
    }

    /// <summary>Reste vom letzten Update entfernen (erst wenn die neue Version sicher läuft).</summary>
    public static void CleanupOld()
    {
        try { File.Delete(ExePath + ".old"); } catch { }
        try { File.Delete(ExePath + ".failed"); } catch { }
        try { File.Delete(Path.Combine(Path.GetDirectoryName(ExePath)!, "SplitDesk.new.exe")); } catch { }
    }

    // ---------------- Rückfall bei fehlerhaftem Update ----------------

    private static PendingUpdate? ReadPending()
    {
        try
        {
            return File.Exists(PendingFile) ? JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(PendingFile)) : null;
        }
        catch { return null; }
    }

    private static void WritePending(PendingUpdate p)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.WriteAllText(PendingFile, JsonSerializer.Serialize(p));
        }
        catch { }
    }

    /// <summary>
    /// Beim Programmstart: Läuft gerade eine frisch installierte Version, die schon mehrmals gestartet
    /// wurde, ohne sich als gesund zu melden? Dann zurückrollen. true = Rückfall läuft, sofort beenden.
    /// </summary>
    public static bool CheckPendingOnStartup()
    {
        var p = ReadPending();
        if (p == null) return false;
        if (p.To != Current.ToString(3))
        {
            try { File.Delete(PendingFile); } catch { }
            return false;
        }
        p.Starts++;
        WritePending(p);
        return p.Starts >= 3 && RollbackIfPending();
    }

    /// <summary>Neue Version läuft stabil: Merker und alte Datei entfernen.</summary>
    public static void ConfirmHealthy()
    {
        if (ReadPending() is { } p && p.To == Current.ToString(3))
        {
            try { File.Delete(PendingFile); } catch { }
            Log.Write($"Update auf {p.To} läuft stabil");
        }
        CleanupOld();
    }

    /// <summary>
    /// Ist ein Update unbestätigt, die vorherige Version wiederherstellen und starten.
    /// Die fehlerhafte Version wird in den Einstellungen übersprungen.
    /// </summary>
    public static bool RollbackIfPending()
    {
        var p = ReadPending();
        if (p == null) return false;
        var cur = ExePath;
        var old = cur + ".old";
        if (!File.Exists(old))
        {
            try { File.Delete(PendingFile); } catch { }
            return false;
        }
        try
        {
            var failed = cur + ".failed";
            if (File.Exists(failed)) File.Delete(failed);
            File.Move(cur, failed);
            File.Move(old, cur);
            try { File.Delete(PendingFile); } catch { }

            var cfg = AppConfig.Load();
            cfg.SkippedVersion = p.To;
            cfg.Save();

            Log.Write($"Update auf {p.To} fehlgeschlagen – zurück auf {p.From}");
            Process.Start(new ProcessStartInfo(cur, $"--background --rolledback={p.To}") { UseShellExecute = false });
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Rückfall fehlgeschlagen: " + ex.Message);
            return false;
        }
    }
}
