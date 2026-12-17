using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace SplitDesk;

/// <summary>
/// Eingebaute Hänger-Messung. Misst, wie lange einzelne Arbeitsschritte dauern, und prüft im
/// Hintergrund, ob die Oberfläche (UI-Thread) zeitweise blockiert ist. Auffälliges landet im Log
/// und als Zusammenfassung im Fehlerbericht – damit Ruckler nicht mehr erraten werden müssen.
/// </summary>
internal static class Perf
{
    /// <summary>Ab dieser Dauer gilt ein Schritt auf dem UI-Thread als langsam.</summary>
    private const double SlowMs = 25;
    /// <summary>Ab dieser Verzögerung gilt der UI-Thread als hängend.</summary>
    private const int HangMs = 120;

    private static readonly DateTime StartedAt = DateTime.UtcNow;
    private static volatile string? _section;   // was der UI-Thread gerade tut
    private static volatile bool _inGame;

    private sealed class Stat
    {
        public long Count, Slow;
        public double Max, Total;
    }

    private static readonly ConcurrentDictionary<string, Stat> Stats = new();
    private static readonly ConcurrentDictionary<string, long> Counters = new();

    private static long _hangs, _hangsInGame;
    private static double _worstHang;
    private static string _worstHangWhere = "";

    /// <summary>Ob gerade ein Spiel im Vordergrund ist (für die Auswertung).</summary>
    public static bool InGame { set => _inGame = value; }

    /// <summary>Schritt messen (UI-Thread).</summary>
    public static void Run(string name, Action action)
    {
        var prev = _section;
        _section = name;
        long t0 = Stopwatch.GetTimestamp();
        try { action(); }
        finally
        {
            _section = prev;
            Record(name, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }
    }

    /// <summary>Dauer eines Schritts melden (z. B. aus einem Hook oder Hintergrund-Thread).</summary>
    public static void Record(string name, double ms, double slowMs = SlowMs)
    {
        var st = Stats.GetOrAdd(name, _ => new Stat());
        lock (st)
        {
            st.Count++;
            st.Total += ms;
            if (ms > st.Max) st.Max = ms;
            if (ms >= slowMs) st.Slow++;
        }
        if (ms >= slowMs) LogLimited("slow:" + name, $"Langsam: {name} {ms:0} ms{(_inGame ? " (im Spiel)" : "")}");
    }

    /// <summary>Häufige Ereignisse zählen (z. B. Fenster-Ereignisse von Windows).</summary>
    public static void Count(string name) => Counters.AddOrUpdate(name, 1, (_, v) => v + 1);

    private static void LogLimited(string key, string text) => Log.WriteLimited("perf:" + key, text);

    // ---------------- Wächter für den UI-Thread ----------------

    private static Thread? _watch;

    /// <summary>Startet die Hintergrundprüfung: Antwortet der UI-Thread nicht rechtzeitig, wird das notiert.</summary>
    public static void StartWatch(Control ui)
    {
        if (_watch != null) return;
        _watch = new Thread(() => Watch(ui)) { IsBackground = true, Name = "SplitDesk-Perf", Priority = ThreadPriority.BelowNormal };
        _watch.Start();
    }

    private static void Watch(Control ui)
    {
        while (true)
        {
            Thread.Sleep(1000);
            try
            {
                if (ui.IsDisposed || !ui.IsHandleCreated) return;
                using var done = new ManualResetEventSlim(false);
                long t0 = Stopwatch.GetTimestamp();
                ui.BeginInvoke(new Action(() => { try { done.Set(); } catch { } }));

                string? seen = null;
                while (!done.Wait(20))
                {
                    double waited = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    if (waited >= HangMs / 2 && seen == null) seen = _section ?? "Windows-Nachricht";
                    if (waited > 10_000) break; // hängt richtig – weiter unten melden
                }
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (ms < HangMs) continue;

                Interlocked.Increment(ref _hangs);
                if (_inGame) Interlocked.Increment(ref _hangsInGame);
                if (ms > _worstHang) { _worstHang = ms; _worstHangWhere = seen ?? "?"; }
                LogLimited("hang:" + seen, $"Oberfläche hing {ms:0} ms (bei: {seen ?? "?"}){(_inGame ? " – im Spiel" : "")}");
                if (!done.IsSet) done.Wait(); // auf das Ende warten, damit das Event nicht zu früh freigegeben wird
            }
            catch (ObjectDisposedException) { return; }
            catch (InvalidOperationException) { return; } // Fenster beim Beenden zerstört
            catch { }
        }
    }

    // ---------------- Bericht ----------------

    /// <summary>Zusammenfassung für den Fehlerbericht.</summary>
    public static string Summary()
    {
        var sb = new StringBuilder();
        var up = DateTime.UtcNow - StartedAt;
        sb.AppendLine($"Laufzeit: {(int)up.TotalHours} h {up.Minutes} min");
        sb.AppendLine($"Oberfläche hing (≥ {HangMs} ms): {Interlocked.Read(ref _hangs)}× (davon im Spiel {Interlocked.Read(ref _hangsInGame)}×)" +
                      (_worstHang > 0 ? $", längster {_worstHang:0} ms bei {_worstHangWhere}" : ""));
        sb.AppendLine();
        sb.AppendLine("Arbeitsschritte (Anzahl · Schnitt · Maximum · langsam):");
        foreach (var (name, st) in Stats.OrderByDescending(kv => kv.Value.Max))
        {
            lock (st)
                sb.AppendLine($"  {name,-32} {st.Count,8}×  Ø {st.Total / Math.Max(1, st.Count),6:0.0} ms  max {st.Max,7:0.0} ms  {st.Slow,5}× langsam");
        }
        sb.AppendLine();
        sb.AppendLine("Ereignisse von Windows (pro Minute):");
        double minutes = Math.Max(1, up.TotalMinutes);
        foreach (var (name, n) in Counters.OrderByDescending(kv => kv.Value))
            sb.AppendLine($"  {name,-32} {n / minutes,10:0}/min  (gesamt {n})");
        return sb.ToString();
    }
}
