namespace SplitDesk;

/// <summary>Kleine Einblendung beim Szenenwechsel: Name, was gerade passiert und ein Fortschrittsbalken.</summary>
internal sealed class SceneToast : AcrylicPopup
{
    private readonly System.Windows.Forms.Timer _hide = new();
    private string _title = "", _text = "";
    private int _percent;

    public SceneToast() => _hide.Tick += (_, _) => { _hide.Stop(); Hide(); };

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x20; // WS_EX_NOACTIVATE | WS_EX_TRANSPARENT: stiehlt weder Fokus noch Klicks
            return cp;
        }
    }

    public void Report(string title, string text, int percent, bool done, Rectangle zone, float scale)
    {
        SetScale(scale);
        (_title, _text, _percent) = (title, text, percent);
        var size = new Size(R(340), R(84));
        var bounds = new Rectangle(zone.X + (zone.Width - size.Width) / 2, zone.Bottom - size.Height - R(24), size.Width, size.Height);
        if (!Visible || Bounds.Size != size) Bounds = bounds; // nicht mit der Maus mitspringen
        _hide.Stop();
        if (done)
        {
            _hide.Interval = text.Length > 12 ? 5000 : 1500; // Hinweise etwas länger stehen lassen
            _hide.Start();
        }
        if (!Visible) Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        Invalidate();
    }

    protected override void PaintContent(Graphics g)
    {
        int pad = R(16);
        using var bold = new Font(TextFont.FontFamily, MathF.Round(14f * S), FontStyle.Bold, GraphicsUnit.Pixel);
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(200, 200, 204));
        using var line = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
        Txt.Draw(g, _title, bold, white, new Rectangle(pad, R(10), Width - 2 * pad, R(24)), line);
        Txt.Draw(g, _text, TextFont, gray, new Rectangle(pad, R(34), Width - 2 * pad, R(20)), line);
        var bar = new RectangleF(pad, R(64), Width - 2 * pad, R(5));
        Fx.FillRound(g, Color.FromArgb(60, 255, 255, 255), bar, bar.Height / 2);
        if (_percent > 0)
            Fx.FillRound(g, Fx.AccentLight(), bar with { Width = Math.Max(bar.Height, bar.Width * _percent / 100f) }, bar.Height / 2);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hide.Dispose();
        base.Dispose(disposing);
    }
}
