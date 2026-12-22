using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Empfängt, was Programme der Taskleiste über ITaskbarList melden: Abzeichen (z. B. Discords roter Punkt
/// für ungelesene Nachrichten) und Fortschritt (Downloads, Installationen, Kopieren).
/// Programme suchen dafür das oberste „Shell_TrayWnd“ – das ist unser Tray-Fenster – und schicken die
/// Meldungen an das dort hinterlegte Fenster („TaskbandHWND“). Wir hinterlegen unser eigenes.
/// </summary>
internal static class Badges
{
    // Meldungen von ITaskbarList (gleiche Nummern wie bei Explorer)
    private const int WM_USER = 0x0400;
    private const int MSG_PROGRESS_VALUE = WM_USER + 64;
    private const int MSG_PROGRESS_STATE = WM_USER + 65;
    private const int MSG_OVERLAY_ICON = WM_USER + 79;
    private const int MSG_OVERLAY_TEXT = WM_USER + 85;

    public const int ProgressMax = 65534; // Windows rechnet den Fortschritt auf 0…65534 um

    [Flags]
    public enum ProgressState { None = 0, Indeterminate = 1, Normal = 2, Error = 4, Paused = 8 }

    private static readonly Dictionary<IntPtr, bool> Overlay = new();
    private static readonly Dictionary<IntPtr, (ProgressState state, int value)> Progress = new();

    /// <summary>Etwas hat sich geändert (UI-Thread).</summary>
    public static event Action? Changed;

    private static Sink? _sink;
    private static IntPtr _tray;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr hwnd, string name, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr hwnd, string name);
    [DllImport("user32.dll")] private static extern bool SendNotifyMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr info);

    /// <summary>Nach dem Start des eigenen Tray-Fensters aufrufen.</summary>
    public static void Attach()
    {
        try
        {
            var tray = OwnTray();
            if (tray == IntPtr.Zero)
            {
                Log.Write("Abzeichen/Fortschritt: kein eigenes Tray-Fenster gefunden – nicht verfügbar");
                return;
            }
            _sink ??= new Sink();
            // Mit Adminrechten blockiert Windows Meldungen normaler Programme – ausdrücklich erlauben
            if (Environment.IsPrivilegedProcess)
                foreach (var m in new[] { MSG_PROGRESS_VALUE, MSG_PROGRESS_STATE, MSG_OVERLAY_ICON, MSG_OVERLAY_TEXT, WM_USER + 50, WM_USER + 60 })
                    ChangeWindowMessageFilterEx(_sink.Handle, (uint)m, 1 /* MSGFLT_ALLOW */, IntPtr.Zero);
            SetProp(tray, "TaskbandHWND", _sink.Handle);
            _tray = tray;
            // Wie Explorer nach dem Anlegen eines Knopfs: Programme melden Abzeichen/Fortschritt daraufhin neu
            uint created = Native.RegisterWindowMessage("TaskbarButtonCreated");
            if (created != 0)
                foreach (var h in Win.AppWindows())
                    if (!Win.IsOwnProcess(h)) SendNotifyMessage(h, created, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) { Log.Write("Abzeichen/Fortschritt: " + ex.Message); }
    }

    public static void Detach()
    {
        try { if (_tray != IntPtr.Zero && Native.IsWindow(_tray)) RemoveProp(_tray, "TaskbandHWND"); } catch { }
        _tray = IntPtr.Zero;
        Overlay.Clear();
        Progress.Clear();
        Changed?.Invoke();
    }

    /// <summary>Das Shell_TrayWnd, das zu SplitDesk gehört (nicht das von Explorer).</summary>
    private static IntPtr OwnTray()
    {
        uint own = (uint)Environment.ProcessId;
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, "Shell_TrayWnd", null)) != IntPtr.Zero)
            if (Win.Pid(h) == own) return h;
        return IntPtr.Zero;
    }

    private static IntPtr _explorerBand;

    /// <summary>Explorers eigenes Taskleisten-Fenster (MSTaskSwWClass), an das wir Unbehandeltes weiterreichen.</summary>
    private static IntPtr ExplorerTaskband()
    {
        if (_explorerBand != IntPtr.Zero && Native.IsWindow(_explorerBand)) return _explorerBand;
        _explorerBand = IntPtr.Zero;
        uint own = (uint)Environment.ProcessId;
        IntPtr tray = IntPtr.Zero;
        while ((tray = FindWindowEx(IntPtr.Zero, tray, "Shell_TrayWnd", null)) != IntPtr.Zero)
        {
            if (Win.Pid(tray) == own) continue;
            var rebar = FindWindowEx(tray, IntPtr.Zero, "ReBarWindow32", null);
            var band = rebar != IntPtr.Zero ? FindWindowEx(rebar, IntPtr.Zero, "MSTaskSwWClass", null) : IntPtr.Zero;
            if (band != IntPtr.Zero) return _explorerBand = band;
        }
        return IntPtr.Zero;
    }

    /// <summary>Alle Fenster mit Abzeichen (auch versteckte, z. B. Discord im Tray).</summary>
    public static IReadOnlyCollection<IntPtr> OverlayWindows => Overlay.Keys;

    public static bool HasOverlay(IntPtr h) => Overlay.TryGetValue(h, out var on) && on;

    public static (ProgressState state, int value) GetProgress(IntPtr h) =>
        Progress.TryGetValue(h, out var p) ? p : (ProgressState.None, 0);

    /// <summary>Einträge geschlossener Fenster entfernen.</summary>
    public static void Prune()
    {
        foreach (var h in Overlay.Keys.Where(k => !Native.IsWindow(k)).ToList()) Overlay.Remove(h);
        foreach (var h in Progress.Keys.Where(k => !Native.IsWindow(k)).ToList()) Progress.Remove(h);
    }

    private static void OnMessage(int msg, IntPtr w, IntPtr l)
    {
        var h = w;
        if (h == IntPtr.Zero) return;
        switch (msg)
        {
            case MSG_OVERLAY_ICON:
                bool on = l != IntPtr.Zero;
                if (HasOverlay(h) == on) return;
                if (on) Overlay[h] = true; else Overlay.Remove(h);
                break;
            case MSG_PROGRESS_STATE:
                var st = (ProgressState)(int)l.ToInt64();
                if (st == ProgressState.None) { if (!Progress.Remove(h)) return; }
                else Progress[h] = (st, GetProgress(h).value);
                break;
            case MSG_PROGRESS_VALUE:
                int v = (int)Math.Clamp(l.ToInt64(), 0, ProgressMax);
                var cur = GetProgress(h);
                // Wert ohne Zustand heißt bei Windows „normal“
                var state = cur.state == ProgressState.None ? ProgressState.Normal : cur.state;
                if (cur.state == state && cur.value == v) return;
                Progress[h] = (state, v);
                break;
            default:
                return;
        }
        Perf.Count("Taskleisten-Abzeichen/Fortschritt");
        Changed?.Invoke();
    }

    /// <summary>Unsichtbares Fenster, an das die Programme ihre Meldungen schicken.</summary>
    private sealed class Sink : NativeWindow
    {
        public Sink() => CreateHandle(new CreateParams { Caption = "SplitDesk-Taskband", Parent = new IntPtr(-3) /* HWND_MESSAGE */ });

        protected override void WndProc(ref Message m)
        {
            // „Vollbild“-Markierung und Tab-Aktivierung an Explorers Taskleiste weiterreichen (nur Fenster-Handles,
            // keine Zeiger – daher gefahrlos per PostMessage)
            if (m.Msg is WM_USER + 50 or WM_USER + 60)
            {
                var target = ExplorerTaskband();
                if (target != IntPtr.Zero) PostMessage(target, m.Msg, m.WParam, m.LParam);
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg is MSG_PROGRESS_VALUE or MSG_PROGRESS_STATE or MSG_OVERLAY_ICON or MSG_OVERLAY_TEXT)
            {
                try { OnMessage(m.Msg, m.WParam, m.LParam); }
                catch (Exception ex) { Log.WriteLimited("badges", "Abzeichen: " + ex.Message); }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }
    }
}
