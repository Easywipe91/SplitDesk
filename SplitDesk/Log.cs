using System.Collections.Concurrent;

namespace SplitDesk;

/// <summary>
/// Kleines Logbuch unter %APPDATA%\SplitDesk\log.txt (zur Fehlersuche).
/// Schreibt in einem eigenen Hintergrund-Thread – Aufrufer (auch Hooks und die Oberfläche)
/// warten nie auf die Festplatte.
/// </summary>
internal static class Log
{
    private static readonly BlockingCollection<string> Queue = new(new ConcurrentQueue<string>(), 1000);
    private static readonly object StartLock = new();
    private static Thread? _writer;
    private static int _pending; // eingereiht, aber noch nicht geschrieben

    private static string FilePath => Path.Combine(AppConfig.Dir, "log.txt");

    public static void Write(string text)
    {
        try
        {
            EnsureWriter();
            // Volle Warteschlange (sollte nie passieren): Zeile verwerfen statt zu blockieren
            Interlocked.Increment(ref _pending);
            if (!Queue.TryAdd($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}")) Interlocked.Decrement(ref _pending);
        }
        catch { }
    }

    private static readonly ConcurrentDictionary<string, long> LastLimited = new();

    /// <summary>Gleiche Art Meldung höchstens einmal pro <paramref name="seconds"/> Sekunden (gegen Log-Fluten).</summary>
    public static void WriteLimited(string key, string text, int seconds = 60)
    {
        long now = Environment.TickCount64;
        if (LastLimited.TryGetValue(key, out var last) && now - last < seconds * 1000L) return;
        LastLimited[key] = now;
        Write(text);
    }

    /// <summary>Alles Ausstehende sofort schreiben (beim Beenden und vor dem Fehlerbericht).</summary>
    public static void Flush()
    {
        try
        {
            var lines = new List<string>();
            while (Queue.TryTake(out var line)) lines.Add(line);
            if (lines.Count > 0)
            {
                Append(lines);
                Interlocked.Add(ref _pending, -lines.Count);
            }
            // Was der Schreib-Thread gerade in der Hand hat, noch abwarten (höchstens 1 s)
            var until = Environment.TickCount64 + 1000;
            while (Volatile.Read(ref _pending) > 0 && Environment.TickCount64 < until) Thread.Sleep(10);
        }
        catch { }
    }

    private static void EnsureWriter()
    {
        if (_writer != null) return;
        lock (StartLock)
        {
            if (_writer != null) return;
            var t = new Thread(Run) { IsBackground = true, Name = "SplitDesk-Log", Priority = ThreadPriority.BelowNormal };
            t.Start();
            _writer = t;
        }
    }

    private static void Run()
    {
        var batch = new List<string>();
        while (true)
        {
            try
            {
                batch.Clear();
                batch.Add(Queue.Take());
                // kurz sammeln, dann in einem Rutsch schreiben
                while (batch.Count < 200 && Queue.TryTake(out var more, 50)) batch.Add(more);
                Append(batch);
                Interlocked.Add(ref _pending, -batch.Count);
            }
            catch { Thread.Sleep(500); }
        }
    }

    private static readonly object FileLock = new();

    private static void Append(List<string> lines)
    {
        lock (FileLock)
        {
            try
            {
                Directory.CreateDirectory(AppConfig.Dir);
                var path = FilePath;
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);
                File.AppendAllLines(path, lines);
            }
            catch { }
        }
    }
}
