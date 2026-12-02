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
            var work = Screen.PrimaryScreen!.WorkingArea;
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
    public Rectangle WorkFor(Point p) => WorkFor(p.X < SplitX);
}
