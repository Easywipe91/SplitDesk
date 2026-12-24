namespace SplitDesk;

/// <summary>Berechnete Bereiche (alles in physischen Pixeln).</summary>
internal sealed class Layout
{
    public Rectangle Monitor { get; private init; }
    public int SplitX { get; private init; }
    public Rectangle LeftZone { get; private init; }
    public Rectangle RightZone { get; private init; }
    public Rectangle LeftWork { get; private init; }
    public Rectangle RightWork { get; private init; }
    /// <summary>Eigene Taskleiste links (leer, wenn keine).</summary>
    public Rectangle TaskbarLeft { get; private init; }
    /// <summary>Eigene Taskleiste rechts (leer, wenn keine).</summary>
    public Rectangle TaskbarRight { get; private init; }
    public Rectangle GameZone { get; private init; }

    public static Layout Compute(AppConfig cfg, int taskbarHeightPx)
    {
        var mon = Screen.PrimaryScreen!.Bounds;
        int split = mon.Left + (int)Math.Round(mon.Width * Math.Clamp(cfg.SplitRatio, 0.1, 0.9));
        var left = Rectangle.FromLTRB(mon.Left, mon.Top, split, mon.Bottom);
        var right = Rectangle.FromLTRB(split, mon.Top, mon.Right, mon.Bottom);
        var game = cfg.GamesOnLeft ? left : right;

        if (!cfg.HideWindowsTaskbar)
        {
            // Original-Taskleiste: Arbeitsbereich von Windows verwenden (ohne Taskleiste)
            var work = TaskbarHider.CurrentWorkArea();
            return new Layout
            {
                Monitor = mon,
                SplitX = split,
                LeftZone = left,
                RightZone = right,
                LeftWork = Rectangle.Intersect(left, work),
                RightWork = Rectangle.Intersect(right, work),
                GameZone = game,
            };
        }

        Rectangle Bar(Rectangle z) => Rectangle.FromLTRB(z.Left, z.Bottom - taskbarHeightPx, z.Right, z.Bottom);
        Rectangle Shrink(Rectangle z) => Rectangle.FromLTRB(z.Left, z.Top, z.Right, z.Bottom - taskbarHeightPx);

        return new Layout
        {
            Monitor = mon,
            SplitX = split,
            LeftZone = left,
            RightZone = right,
            LeftWork = cfg.BarOnLeft ? Shrink(left) : left,
            RightWork = cfg.BarOnRight ? Shrink(right) : right,
            TaskbarLeft = cfg.BarOnLeft ? Bar(left) : Rectangle.Empty,
            TaskbarRight = cfg.BarOnRight ? Bar(right) : Rectangle.Empty,
            GameZone = game,
        };
    }

    public Rectangle WorkFor(bool leftSide) => leftSide ? LeftWork : RightWork;

    /// <summary>
    /// Platz auf einer Hälfte: <see cref="SlotKind.Full"/> = ganze Hälfte,
    /// <see cref="SlotKind.ColLeft"/>/<see cref="SlotKind.ColRight"/> = linke/rechte Spalte der Hälfte.
    /// </summary>
    public Rectangle Slot(bool leftHalf, SlotKind kind)
    {
        var w = WorkFor(leftHalf);
        int lw = w.Width / 2;
        return kind switch
        {
            SlotKind.ColLeft => new Rectangle(w.X, w.Y, lw, w.Height),
            SlotKind.ColRight => new Rectangle(w.X + lw, w.Y, w.Width - lw, w.Height),
            _ => w,
        };
    }

    /// <summary>Welcher Platz passt zu diesem Rechteck? (null = keiner)</summary>
    public (bool leftHalf, SlotKind kind)? SlotOf(Rectangle r)
    {
        foreach (var left in new[] { true, false })
            foreach (var kind in new[] { SlotKind.Full, SlotKind.ColLeft, SlotKind.ColRight })
                if (Win.Near(Slot(left, kind), r, 3)) return (left, kind); // der dünne Fensterrahmen ragt etwas über
        return null;
    }
    public Rectangle WorkFor(Point p) => WorkFor(p.X < SplitX);
}

/// <summary>Art des Platzes auf einer Hälfte.</summary>
internal enum SlotKind { Full, ColLeft, ColRight }
