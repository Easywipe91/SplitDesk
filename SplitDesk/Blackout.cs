using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Läuft auf einer Hälfte ein Vollbild (z. B. ein Video) und ist die andere Hälfte leer, wird sie schwarz –
/// auf einem OLED sind die Pixel dort dann wirklich aus. Sobald man die Maus dorthin bewegt oder ein
/// Fenster auftaucht, ist die Hälfte sofort wieder da.
/// </summary>
internal sealed class Blackout : Form
{
    private const int StartDelayMs = 1000;  // so lange muss die Hälfte leer sein, bevor sie schwarz wird
    private const int RevealMs = 3000;      // nach der letzten Mausbewegung dort
    private const int JitterPx = 3;         // kleines Zittern der Maus zählt nicht als Bewegung

    private readonly Func<AppConfig> _cfg;
    private readonly Func<Rectangle?> _emptyHalf;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private long _emptySince, _revealUntil;
    private Point _mouse;

    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);
    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public bool Icon; public int X, Y; public IntPtr Mask, Color; }

    public Blackout(Func<AppConfig> cfg, Func<Rectangle?> emptyHalf)
    {
        _cfg = cfg;
        _emptyHalf = emptyHalf;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        Cursor = InvisibleCursor();
        _timer.Tick += (_, _) => Step();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST) | 0x08000000 /* WS_EX_NOACTIVATE */;
            return cp;
        }
    }

    /// <summary>Regelmäßig aufrufen (Takt): Die genaue Überwachung läuft nur, solange es ein Vollbild gibt.</summary>
    public void Check()
    {
        if (_timer.Enabled || !_cfg().BlackoutOtherHalf || _emptyHalf() == null) return;
        _emptySince = Environment.TickCount64;
        _revealUntil = 0;
        _mouse = System.Windows.Forms.Cursor.Position;
        _timer.Start();
    }

    private void Step()
    {
        try
        {
            if (!_cfg().BlackoutOtherHalf || _emptyHalf() is not { } zone)
            {
                Stop();
                return;
            }

            long now = Environment.TickCount64;
            var p = System.Windows.Forms.Cursor.Position;
            if (Math.Abs(p.X - _mouse.X) > JitterPx || Math.Abs(p.Y - _mouse.Y) > JitterPx)
            {
                _mouse = p;
                if (zone.Contains(p)) _revealUntil = now + RevealMs;
                else _revealUntil = Math.Min(_revealUntil, now + 500); // Maus wieder beim Video
            }

            if (now < _revealUntil || now - _emptySince < StartDelayMs || OwnPopupIn(zone))
            {
                if (Visible) Hide();
                return;
            }

            if (Bounds != zone) Bounds = zone;
            if (!Visible) Show();
            // Eigene Leiste und andere „immer im Vordergrund“-Fenster können sich darüber schieben
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, zone.X, zone.Y, zone.Width, zone.Height, Native.SWP_NOACTIVATE);
        }
        catch (Exception ex)
        {
            Stop();
            Log.WriteLimited("blackout", "Schwarze Hälfte: " + ex);
        }
    }

    private void Stop()
    {
        _timer.Stop();
        if (Visible) Hide();
    }

    /// <summary>Offenes Startmenü, Flyout oder Kontextmenü von SplitDesk auf dieser Hälfte nicht verdecken.</summary>
    private bool OwnPopupIn(Rectangle zone)
    {
        foreach (Form f in Application.OpenForms)
            if (f != this && f is AcrylicPopup && f.Visible && f.Bounds.IntersectsWith(zone)) return true;
        return false;
    }

    private static Cursor InvisibleCursor()
    {
        try
        {
            using var color = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var mask = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format1bppIndexed);
            var data = mask.LockBits(new Rectangle(0, 0, 32, 32), System.Drawing.Imaging.ImageLockMode.WriteOnly, mask.PixelFormat);
            var ones = new byte[data.Stride * 32];
            Array.Fill(ones, (byte)0xFF); // Maske 1 + Farbe 0 = durchsichtig
            Marshal.Copy(ones, 0, data.Scan0, ones.Length);
            mask.UnlockBits(data);
            var info = new ICONINFO { Icon = false, Mask = mask.GetHbitmap(Color.White), Color = color.GetHbitmap(Color.FromArgb(0)) };
            var h = CreateIconIndirect(ref info);
            Native.DeleteObject(info.Mask);
            Native.DeleteObject(info.Color);
            return h == IntPtr.Zero ? Cursors.Default : new Cursor(h);
        }
        catch { return Cursors.Default; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
