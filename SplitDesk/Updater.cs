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
    private const string LatestApi = "https://api.github.com/repos/Easywipe91/SplitDesk/releases/latest";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    internal sealed record Release(Version Version, string Tag, string DownloadUrl, string Notes);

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

            string? url = null;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                if (string.Equals(asset.GetProperty("name").GetString(), "SplitDesk.exe", StringComparison.OrdinalIgnoreCase))
                    url = asset.GetProperty("browser_download_url").GetString();
            }
            if (url == null) return null;
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new Release(version, tag, url, notes);
        }
        catch (Exception ex)
        {
            Log.Write("Update-Prüfung: " + ex.Message);
            return null;
        }
    }

    /// <summary>Lädt die neue .exe neben die laufende (SplitDesk.new.exe).</summary>
    public static async Task<string?> DownloadAsync(Release release)
    {
        var target = Path.Combine(Path.GetDirectoryName(ExePath)!, "SplitDesk.new.exe");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
            req.Headers.UserAgent.ParseAdd("SplitDesk-Updater");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            await using (var file = File.Create(target))
                await resp.Content.CopyToAsync(file);

            // Plausibilitätsprüfung: Windows-Programm ("MZ") und nicht winzig
            var info = new FileInfo(target);
            using (var fs = File.OpenRead(target))
            {
                if (info.Length < 200_000 || fs.ReadByte() != 'M' || fs.ReadByte() != 'Z')
                    throw new InvalidDataException("Download ist keine gültige .exe");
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
    public static bool Install(string newExe)
    {
        var cur = ExePath;
        var old = cur + ".old";
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(cur, old);          // laufende .exe darf umbenannt werden
            File.Move(newExe, cur);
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

    /// <summary>Reste vom letzten Update entfernen.</summary>
    public static void CleanupOld()
    {
        try { File.Delete(ExePath + ".old"); } catch { }
        try { File.Delete(Path.Combine(Path.GetDirectoryName(ExePath)!, "SplitDesk.new.exe")); } catch { }
    }
}
