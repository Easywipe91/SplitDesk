using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Chrome, Edge und andere Chromium-Programme holen ihr Fenster bei jedem Mausklick nach vorne und setzen dabei im Vollbild
/// jedes Mal wieder die Monitorgröße (HWNDMessageHandler::OnWindowPosChanging) – das Video blitzte kurz über beide Hälften.
/// Sie tun das nur bei Fenstern ohne Besitzer. Deshalb gehört das Vollbild-Fenster, solange es auf einer Hälfte liegt,
/// einem unsichtbaren Fenster desselben Browser-Threads. So hängt es an keinem fremden Programm: Endet SplitDesk
/// unerwartet, läuft der Browser normal weiter.
/// </summary>
internal static class ChromiumFullscreen
{
    private const int GWLP_HWNDPARENT = -8;
    private const long WS_POPUP = 0x80000000;

    private static readonly Dictionary<IntPtr, (IntPtr owner, bool addedAppWindow)> Held = new();

    public static void Hold(IntPtr h)
    {
        try
        {
            foreach (var dead in Held.Keys.Where(k => !Native.IsWindow(k)).ToList()) Held.Remove(dead);
            if (Held.ContainsKey(h) || !Win.ClassName(h).StartsWith("Chrome_WidgetWin_")) return;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return; // hat schon einen Besitzer
            if ((Win.Style(h) & Native.WS_CAPTION) == Native.WS_CAPTION) return; // kein echtes Vollbild
            var owner = HiddenWindow(h);
            if (owner == IntPtr.Zero)
            {
                Log.WriteLimited("chromium", $"Vollbild: kein Hilfsfenster gefunden bei {Win.ExeName(h)}");
                return;
            }
            long ex = Win.ExStyle(h);
            bool add = (ex & Native.WS_EX_APPWINDOW) == 0;
            // Fenster mit Besitzer fehlen sonst in Taskleiste und Alt+Tab
            if (add) Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, (IntPtr)(ex | Native.WS_EX_APPWINDOW));
            Native.SetWindowLongPtr(h, Native.GWL_STYLE, (IntPtr)(Win.Style(h) | WS_POPUP));
            Native.SetWindowLongPtr(h, GWLP_HWNDPARENT, owner);
            Held[h] = (owner, add);
            if (Program.TestMode) Log.Write($"TEST Besitzer {Win.ClassName(owner)} → {GetParent(h) == owner}");
        }
        catch (Exception ex) { Log.WriteLimited("chromium", "Vollbild festhalten: " + ex.Message); }
    }

    public static void Release(IntPtr h)
    {
        if (!Held.Remove(h, out var old) || !Native.IsWindow(h)) return;
        if (Native.GetWindow(h, Native.GW_OWNER) == old.owner) Native.SetWindowLongPtr(h, GWLP_HWNDPARENT, IntPtr.Zero);
        long style = Win.Style(h), ex = Win.ExStyle(h);
        if ((style & WS_POPUP) != 0) Native.SetWindowLongPtr(h, Native.GWL_STYLE, (IntPtr)(style & ~WS_POPUP));
        if (old.addedAppWindow && (ex & Native.WS_EX_APPWINDOW) != 0)
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, (IntPtr)(ex & ~Native.WS_EX_APPWINDOW));
    }

    public static void ReleaseAll()
    {
        foreach (var h in Held.Keys.ToList()) Release(h);
    }

    /// <summary>Dauerhaft unsichtbares Fenster im selben Thread (Chromium hat dort immer mehrere für interne Meldungen).</summary>
    private static IntPtr HiddenWindow(IntPtr h)
    {
        var found = IntPtr.Zero;
        var names = new List<string>();
        EnumThreadWindows(Native.GetWindowThreadProcessId(h, out _), (w, _) =>
        {
            if (w == h || Native.IsWindowVisible(w) || Native.GetWindow(w, Native.GW_OWNER) != IntPtr.Zero) return true;
            var cls = Win.ClassName(w);
            names.Add(cls);
            // Keine Browserfenster (die können verschwinden oder sichtbar werden) und keine Eingabehilfen von Windows
            if (cls.StartsWith("Chrome_WidgetWin_") || !(cls.StartsWith("Chrome_") || cls.StartsWith("Base_"))) return true;
            if (found == IntPtr.Zero) found = w;
            return true;
        }, IntPtr.Zero);
        if (Program.TestMode) Log.Write("TEST Hilfsfenster: " + string.Join(", ", names));
        return found;
    }

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumProc proc, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
}
