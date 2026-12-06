using System.Drawing.Drawing2D;

namespace SplitDesk;

/// <summary>Wählbare Formen und Farben für den Startknopf der eigenen Taskleiste.</summary>
internal static class StartIcon
{
    public static readonly string[] Shapes =
    {
        "SplitDesk", L.T("Windows", "Windows"), L.T("Kacheln rund", "Rounded tiles"), L.T("Kreis", "Circle"),
        L.T("Ring", "Ring"), L.T("Raute", "Diamond"), L.T("Sechseck", "Hexagon"), L.T("Stern", "Star"),
        L.T("Menü", "Menu"), L.T("Blüte", "Blossom"),
    };

    public static readonly string[] ColorNames =
    {
        L.T("Akzentfarbe", "Accent color"), L.T("Weiß", "White"), L.T("Blau", "Blue"), L.T("Türkis", "Teal"),
        L.T("Grün", "Green"), L.T("Gold", "Gold"), L.T("Orange", "Orange"), L.T("Rot", "Red"),
        L.T("Pink", "Pink"), L.T("Lila", "Purple"),
    };

    private static readonly Color[] Fixed =
    {
        Color.Empty, Color.FromArgb(242, 242, 242), Color.FromArgb(59, 130, 246), Color.FromArgb(45, 212, 191),
        Color.FromArgb(34, 197, 94), Color.FromArgb(250, 204, 21), Color.FromArgb(249, 115, 22),
        Color.FromArgb(239, 68, 68), Color.FromArgb(236, 72, 153), Color.FromArgb(168, 85, 247),
    };

    public static Color ColorFor(int index, Color accent) =>
        index <= 0 || index >= Fixed.Length ? accent : Fixed[index];

    /// <summary>Symbol zentriert in <paramref name="box"/> zeichnen, Kantenlänge <paramref name="sz"/>.</summary>
    public static void Draw(Graphics g, RectangleF box, float sz, int shape, Color color)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float x = box.X + (box.Width - sz) / 2f, y = box.Y + (box.Height - sz) / 2f;
        float cx = x + sz / 2f, cy = y + sz / 2f;
        using var brush = new SolidBrush(color);
        using var faded = new SolidBrush(Color.FromArgb(140, color));
        switch (shape)
        {
            default: // SplitDesk: zwei Hälften
            {
                float gap = sz * 0.1f, half = (sz - gap) / 2, hgt = sz * 0.82f, top = y + (sz - hgt) / 2f;
                Fx.FillRound(g, color, new RectangleF(x, top, half, hgt), sz * 0.12f);
                Fx.FillRound(g, Color.FromArgb(185, 190, 200), new RectangleF(x + half + gap, top, half, hgt), sz * 0.12f);
                break;
            }
            case 1:
            case 2: // vier Kacheln (eckig / rund)
            {
                float gap = sz * 0.08f, q = (sz - gap) / 2f, rad = shape == 2 ? q * 0.3f : 0f;
                foreach (var (dx, dy) in new[] { (0f, 0f), (q + gap, 0f), (0f, q + gap), (q + gap, q + gap) })
                {
                    var r = new RectangleF(x + dx, y + dy, q, q);
                    if (rad > 0) Fx.FillRound(g, color, r, rad);
                    else g.FillRectangle(brush, r);
                }
                break;
            }
            case 3:
                g.FillEllipse(brush, x + sz * 0.06f, y + sz * 0.06f, sz * 0.88f, sz * 0.88f);
                break;
            case 4:
            {
                float w = sz * 0.14f;
                using var pen = new Pen(color, w);
                g.DrawEllipse(pen, x + w, y + w, sz - 2 * w, sz - 2 * w);
                break;
            }
            case 5:
                g.FillPolygon(brush, new[] { new PointF(cx, y), new PointF(x + sz, cy), new PointF(cx, y + sz), new PointF(x, cy) });
                break;
            case 6:
                g.FillPolygon(brush, Polygon(cx, cy, sz / 2f, 6, -90));
                break;
            case 7:
            {
                var pts = new PointF[10];
                for (int i = 0; i < 10; i++)
                {
                    double a = (-90 + i * 36) * Math.PI / 180;
                    float rr = i % 2 == 0 ? sz / 2f : sz * 0.21f;
                    pts[i] = new PointF(cx + (float)Math.Cos(a) * rr, cy + (float)Math.Sin(a) * rr);
                }
                g.FillPolygon(brush, pts);
                break;
            }
            case 8:
            {
                float h = sz * 0.13f;
                for (int i = 0; i < 3; i++)
                    Fx.FillRound(g, color, new RectangleF(x + sz * 0.05f, y + sz * 0.18f + i * sz * 0.29f, sz * 0.9f, h), h / 2);
                break;
            }
            case 9: // Blüte: zwei gekreuzte Blätter
            {
                using var v = Leaf(cx, cy, sz, vertical: true);
                using var hz = Leaf(cx, cy, sz, vertical: false);
                g.FillPath(faded, hz);
                g.FillPath(brush, v);
                break;
            }
        }
        g.SmoothingMode = old;
    }

    private static PointF[] Polygon(float cx, float cy, float r, int n, double startDeg)
    {
        var pts = new PointF[n];
        for (int i = 0; i < n; i++)
        {
            double a = (startDeg + i * 360.0 / n) * Math.PI / 180;
            pts[i] = new PointF(cx + (float)Math.Cos(a) * r, cy + (float)Math.Sin(a) * r);
        }
        return pts;
    }

    private static GraphicsPath Leaf(float cx, float cy, float sz, bool vertical)
    {
        float l = sz / 2f, w = sz * 0.42f;
        var p = new GraphicsPath();
        if (vertical)
        {
            p.AddBezier(cx, cy - l, cx - w, cy - l * 0.35f, cx - w, cy + l * 0.35f, cx, cy + l);
            p.AddBezier(cx, cy + l, cx + w, cy + l * 0.35f, cx + w, cy - l * 0.35f, cx, cy - l);
        }
        else
        {
            p.AddBezier(cx - l, cy, cx - l * 0.35f, cy - w, cx + l * 0.35f, cy - w, cx + l, cy);
            p.AddBezier(cx + l, cy, cx + l * 0.35f, cy + w, cx - l * 0.35f, cy + w, cx - l, cy);
        }
        p.CloseFigure();
        return p;
    }
}
