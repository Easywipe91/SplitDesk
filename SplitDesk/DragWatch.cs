using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Erkennt, wenn eine Datei (oder Text, Bild …) über die eigene Leiste gezogen wird, und holt dann das Fenster unter der Maus
/// nach vorne. Absichtlich ohne echtes Ablageziel: Läuft SplitDesk mit Adminrechten, liefert Windows dort keine Drag-Ereignisse.
/// </summary>
internal sealed class DragWatch : IDisposable
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly SplitTaskbar[] _bars;
    private bool _pressed, _ignore;
    private SplitTaskbar? _over;

    public DragWatch(SplitTaskbar[] bars)
    {
        _bars = bars;
        _timer.Tick += (_, _) => Check();
        _timer.Start();
    }

    private void Check()
    {
        int button = GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 0x02 : 0x01;
        if ((Native.GetAsyncKeyState(button) & 0x8000) == 0)
        {
            _pressed = false;
            Leave();
            return;
        }
        var p = Cursor.Position;
        if (!_pressed)
        {
            _pressed = true;
            _ignore = _bars.Any(b => b.OwnsPoint(p)); // auf der Leiste gedrückt: Klick oder Symbol verschieben
        }
        if (_ignore) return;
        var bar = _bars.FirstOrDefault(b => b.OwnsPoint(p));
        if (bar == null || !IsDataDrag())
        {
            Leave();
            return;
        }
        if (_over != bar) Leave();
        _over = bar;
        bar.DragHover(p);
    }

    private void Leave()
    {
        if (_over is { } bar && bar.DragLeave()) _over = null;
    }

    /// <summary>Zieht gerade ein Programm Daten (nicht ein Fenster, eine Markierung oder einen Schieberegler)?</summary>
    private static bool IsDataDrag()
    {
        var image = FindWindow("SysDragImage", null); // halbdurchsichtiges Bild am Zeiger, z. B. aus dem Explorer
        if (image != IntPtr.Zero && Native.IsWindowVisible(image)) return true;
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(0, ref info) && info.hwndCapture != IntPtr.Zero
               && Win.ClassName(info.hwndCapture) == "CLIPBRDWNDCLASS"; // hier hält OLE die Maus während des Ziehens fest
    }

    public void Dispose() => _timer.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public Native.RECT rcCaret;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? title);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
}
