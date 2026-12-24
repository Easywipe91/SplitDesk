using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SplitDesk;

/// <summary>Hilfsfunktionen rund um Fenster und Prozesse.</summary>
internal static class Win
{
    // Wird auch vom Tastatur-Hook-Thread gelesen → threadsicher
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, string> ExeCache = new();
    // Prozesse, deren Name nicht lesbar war (geschützte Systemprozesse): eine Weile nicht erneut versuchen
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, long> UnreadablePid = new();
    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    public static string Title(IntPtr h)
    {
        int n = Native.GetWindowTextLength(h);
        if (n <= 0) return "";
        var sb = new StringBuilder(n + 1);
        Native.GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ClassName(IntPtr h)
    {
        var sb = new StringBuilder(256);
        Native.GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static long Style(IntPtr h) => Native.GetWindowLongPtr(h, Native.GWL_STYLE).ToInt64();
    public static long ExStyle(IntPtr h) => Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();

    public static bool IsCloaked(IntPtr h) =>
        Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out int v, sizeof(int)) == 0 && v != 0;

    public static Rectangle Rect(IntPtr h)
    {
        Native.GetWindowRect(h, out var r);
        return r.ToRectangle();
    }

    /// <summary>Sichtbarer Rahmen ohne die unsichtbaren Resize-Ränder von Windows 10/11.</summary>
    public static Rectangle VisibleRect(IntPtr h)
    {
        if (Native.DwmGetWindowAttribute(h, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT r,
                Marshal.SizeOf<Native.RECT>()) == 0)
            return r.ToRectangle();
        return Rect(h);
    }

    public static uint Pid(IntPtr h)
    {
        Native.GetWindowThreadProcessId(h, out uint pid);
        return pid;
    }

    public static bool IsOwnProcess(IntPtr h) => Pid(h) == OwnPid;

    public static string? ProcessPath(uint pid)
    {
        var hp = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hp == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return Native.QueryFullProcessImageName(hp, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            Native.CloseHandle(hp);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder? id);

    /// <summary>App-ID eines Store-/MSIX-Programms (bleibt bei Updates gleich – anders als der Ordner mit Versionsnummer).</summary>
    public static string? ProcessAumid(uint pid)
    {
        var hp = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hp == IntPtr.Zero) return null;
        try
        {
            uint len = 512;
            var sb = new StringBuilder((int)len);
            return GetApplicationUserModelId(hp, ref len, sb) == 0 && sb.Length > 0 ? sb.ToString() : null;
        }
        catch { return null; }
        finally
        {
            Native.CloseHandle(hp);
        }
    }

    /// <summary>Exe-Name in Kleinbuchstaben, z. B. "eldenring.exe" ("" wenn nicht lesbar).</summary>
    public static string ExeName(IntPtr h)
    {
        if (ExeCache.TryGetValue(h, out var cached)) return cached;
        uint pid = Pid(h);
        if (pid == 0) return "";
        long now = Environment.TickCount64;
        if (UnreadablePid.TryGetValue(pid, out var until) && now < until) return "";

        string exe = "";
        var path = ProcessPath(pid);
        if (path != null)
        {
            exe = Path.GetFileName(path);
        }
        else
        {
            // Teurer Weg (geht alle Prozesse durch) – nur einmal pro Prozess, danach 30 s Pause
            try { using var p = Process.GetProcessById((int)pid); exe = p.ProcessName + ".exe"; } catch { /* Prozess weg */ }
        }
        exe = exe.ToLowerInvariant();
        if (exe.Length > 0) ExeCache[h] = exe;
        else UnreadablePid[pid] = now + 30_000;
        return exe;
    }

    public static void PruneCache()
    {
        foreach (var h in ExeCache.Keys)
            if (!Native.IsWindow(h)) ExeCache.TryRemove(h, out _);
        long now = Environment.TickCount64;
        foreach (var (pid, until) in UnreadablePid)
            if (now >= until) UnreadablePid.TryRemove(pid, out _);
    }

    private static readonly HashSet<string> ShellClasses = new()
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    public static bool IsShellWindow(IntPtr h) => ShellClasses.Contains(ClassName(h));

    private static List<IntPtr> _appWindows = new();
    private static long _appWindowsAt;

    /// <summary>
    /// Alle Programmfenster (Z-Reihenfolge, oberstes zuerst). Kurz zwischengespeichert,
    /// damit beide Taskleisten und andere Teile nicht jedes Mal neu alle Fenster abfragen.
    /// </summary>
    public static IReadOnlyList<IntPtr> AppWindows()
    {
        long now = Environment.TickCount64;
        if (now - _appWindowsAt < 250) return _appWindows;
        var list = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (IsAppWindow(h, includeOwn: true)) list.Add(h); // eigene Fenster (Einstellungen) gehören auch in die Leiste
            return true;
        }, IntPtr.Zero);
        _appWindows = list;
        _appWindowsAt = now;
        return list;
    }

    /// <summary>Nach Fenster-Ereignissen: nächste Abfrage frisch holen.</summary>
    public static void InvalidateAppWindows() => _appWindowsAt = 0;

    /// <summary>Fenster, die in eine Taskleiste gehören (ähnlich Alt+Tab).</summary>
    public static bool IsAppWindow(IntPtr h, bool includeOwn = false)
    {
        if (!Native.IsWindowVisible(h)) return false;
        long ex = ExStyle(h);
        bool appWindow = (ex & Native.WS_EX_APPWINDOW) != 0;
        if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero && !appWindow) return false;
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0 && !appWindow) return false;
        if (Native.GetWindowTextLength(h) == 0) return false;
        if (IsCloaked(h)) return false;
        if (IsShellWindow(h)) return false;
        if (!includeOwn && IsOwnProcess(h)) return false;
        return true;
    }

    /// <summary>Inhalt des Fensters (ohne Rahmen und Titelleiste) in Bildschirmkoordinaten.</summary>
    private static Rectangle ClientRect(IntPtr h)
    {
        var p = new Point();
        return GetClientRect(h, out var c) && ClientToScreen(h, ref p)
            ? new Rectangle(p.X, p.Y, c.ToRectangle().Width, c.ToRectangle().Height)
            : Rectangle.Empty;
    }

    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out Native.RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref Point p);

    /// <summary>Positioniert ein Fenster so, dass es "target" ohne Lücke am Rand füllt.</summary>
    public static void SnapTo(IntPtr h, Rectangle target)
    {
        var wr = Rect(h);
        var fr = VisibleRect(h);
        int l = fr.Left - wr.Left, t = fr.Top - wr.Top, r = wr.Right - fr.Right, b = wr.Bottom - fr.Bottom;
        // Zwischen sichtbarem Rand und Inhalt liegt der dünne Windows-Rahmen (1–2 Pixel, je nach Skalierung). Er ist
        // durchsichtig – das Fenster um ihn größer machen, damit der Inhalt genau bis an die Kante reicht.
        var inner = ClientRect(h);
        static int Line(int gap) => gap is >= 1 and <= 3 ? gap : 0;
        l += Line(inner.Left - fr.Left);
        t += Line(inner.Top - fr.Top);
        r += Line(fr.Right - inner.Right);
        b += Line(fr.Bottom - inner.Bottom);
        Native.SetWindowPos(h, IntPtr.Zero,
            target.Left - l, target.Top - t,
            target.Width + l + r, target.Height + t + b,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
    }

    public static void Activate(IntPtr h)
    {
        if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
        Native.SetForegroundWindow(h);
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);

    /// <summary>
    /// Programm, Datei, Ordner oder Link öffnen – immer mit normalen Rechten. Läuft SplitDesk mit Adminrechten
    /// (schneller Start), übernimmt der Explorer das Öffnen, sonst liefe alles Gestartete auch als Admin.
    /// </summary>
    public static void Open(string target)
    {
        try
        {
            // Pfad gibt es nicht mehr (z. B. Store-App nach Update in neuem Versionsordner)?
            // Nicht dem Explorer übergeben – der würde sonst einfach „Dokumente“ öffnen.
            if (Path.IsPathRooted(target) && !File.Exists(target) && !Directory.Exists(target))
            {
                var moved = Pins.PackagedLaunch(target);
                if (moved == null)
                {
                    Log.Write($"Öffnen: {target} gibt es nicht mehr");
                    return;
                }
                Log.Write($"Öffnen: {target} gibt es nicht mehr → {moved}");
                target = moved;
            }
            // Läuft das Programm schon (z. B. im Infobereich), darf es sein Fenster selbst nach vorne holen
            AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            if (Environment.IsPrivilegedProcess || target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            else
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write($"Öffnen fehlgeschlagen ({target}): {ex.Message}");
        }
    }

    /// <summary>Fenster sicher in den Vordergrund holen – auch wenn Windows das gerade sperrt (z. B. nach der Win-Taste).</summary>
    public static void ForceActivate(IntPtr h)
    {
        var fg = Native.GetForegroundWindow();
        uint fgThread = Native.GetWindowThreadProcessId(fg, out _);
        uint me = Native.GetCurrentThreadId();
        if (fg != IntPtr.Zero && fgThread != me && Native.AttachThreadInput(me, fgThread, true))
        {
            Native.BringWindowToTop(h);
            Native.SetForegroundWindow(h);
            Native.AttachThreadInput(me, fgThread, false);
        }
        else Native.SetForegroundWindow(h);
    }

    /// <summary>Drückt die Tasten nacheinander und lässt sie in umgekehrter Reihenfolge los.</summary>
    public static void Tap(params byte[] keys)
    {
        foreach (var k in keys) Native.keybd_event(k, 0, 0, UIntPtr.Zero);
        foreach (var k in Enumerable.Reverse(keys)) Native.keybd_event(k, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    public static Point Center(Rectangle r) => new(r.Left + r.Width / 2, r.Top + r.Height / 2);

    public static bool Near(Rectangle a, Rectangle b, int tol) =>
        Math.Abs(a.Left - b.Left) <= tol && Math.Abs(a.Top - b.Top) <= tol &&
        Math.Abs(a.Right - b.Right) <= tol && Math.Abs(a.Bottom - b.Bottom) <= tol;
}
