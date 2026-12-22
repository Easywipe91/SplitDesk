namespace SplitDesk;

/// <summary>Schmaler Fortschrittsbalken in der Windows-Akzentfarbe (hell und dunkel).</summary>
internal sealed class ThinBar : Control
{
    private int _percent;

    public ThinBar()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Percent
    {
        get => _percent;
        set
        {
            value = Math.Clamp(value, 0, 100);
            if (value == _percent) return;
            _percent = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 2 || Height < 2) return;
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float r = (Height - 1) / 2f;
        Fx.FillRound(g, Color.FromArgb(90, 128, 128, 128), new RectangleF(0, 0, Width - 1, Height - 1), r);
        if (_percent > 0)
            Fx.FillRound(g, SystemColors.Highlight, new RectangleF(0, 0, Math.Max(Height - 1, (Width - 1) * _percent / 100f), Height - 1), r);
    }
}
