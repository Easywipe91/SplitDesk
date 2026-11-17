namespace SplitDesk;

/// <summary>Kleines Logbuch unter %APPDATA%\SplitDesk\log.txt (zur Fehlersuche).</summary>
internal static class Log
{
    private static readonly object Lock = new();

    public static void Write(string text)
    {
        try
        {
            lock (Lock)
            {
                var path = Path.Combine(AppConfig.Dir, "log.txt");
                Directory.CreateDirectory(AppConfig.Dir);
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
