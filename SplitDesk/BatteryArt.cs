using System.Drawing;
using System.Drawing.Drawing2D;

namespace SplitDesk
{
    /// <summary>Zeichnet den Akku: weißer Rahmen mit schwarzen Kanten, farbiger Füllstand, wahlweise mit Prozentzahl.</summary>
    internal static class BatteryArt
    {
        public static void Draw(Graphics g, RectangleF r, int level, bool charging, bool number, bool percentSign)
        {
            var saved = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float h = r.Height, edge = System.Math.Max(1f, h * 0.055f), band = System.Math.Max(1f, h * 0.085f);
            float capW = r.Width * 0.085f;
            var body = new RectangleF(r.X, r.Y, r.Width - capW, h);
            var frame = charging && number ? Color.FromArgb(120, 200, 255) : Color.White;

            // Pluspol (zuerst, der Rumpf überdeckt seine linke Seite)
            var cap = new RectangleF(body.Right - h * 0.2f, r.Y + h * 0.27f, capW + h * 0.2f, h * 0.46f);
            Fill(g, Color.Black, cap, h * 0.12f);
            Fill(g, frame, Inset(cap, edge), h * 0.08f);

            Fill(g, Color.Black, body, h * 0.27f);
            Fill(g, frame, Inset(body, edge), h * 0.23f);
            var dark = Inset(body, edge + band);
            Fill(g, Color.Black, dark, h * 0.15f);
            var inner = Inset(dark, edge);

            using (var path = Round(inner, h * 0.09f))
            {
                var clip = g.Save();
                g.SetClip(path, CombineMode.Intersect);
                using (var empty = new SolidBrush(number ? Color.FromArgb(72, 72, 76) : Color.White))
                    g.FillRectangle(empty, inner);
                var color = level <= 15 ? Color.FromArgb(234, 20, 20)
                    : level <= 35 ? Color.FromArgb(255, 108, 0)
                    : level <= 60 ? Color.FromArgb(255, 221, 0)
                    : Color.FromArgb(0, 200, 8);
                using (var fill = new SolidBrush(color))
                    g.FillRectangle(fill, inner.X, inner.Y, System.Math.Max(2f, inner.Width * level / 100f), inner.Height);
                g.Restore(clip);
            }

            if (number) Number(g, inner, percentSign ? level + "%" : level.ToString());
            else if (charging) Bolt(g, inner);
            g.Restore(saved);
        }

        /// <summary>Höhe und Breite, damit die Zahl so groß ist wie Text mit dieser Schriftgröße (Uhr: 12 px).</summary>
        public static SizeF SizeFor(float fontPx, string text)
        {
            float h = fontPx * 17f / 12f;
            float border = 2 * System.Math.Max(1f, h * 0.055f) + System.Math.Max(1f, h * 0.085f);
            using (var path = TextPath(text))
            {
                var box = path.GetBounds();
                float textW = box.Width * ((h - 2 * border) * 0.86f / box.Height);
                float w = (textW / 0.94f + 2 * border) / (1 - 0.085f);
                return new SizeF(System.Math.Max(h * 1.9f, w), h);
            }
        }

        private static GraphicsPath TextPath(string text)
        {
            FontFamily family;
            try { family = new FontFamily("Segoe UI"); }
            catch (System.ArgumentException) { family = FontFamily.GenericSansSerif; }
            using (family)
            {
                var path = new GraphicsPath();
                path.AddString(text, family, (int)FontStyle.Bold, 100f, PointF.Empty, StringFormat.GenericTypographic);
                return path;
            }
        }

        private static void Number(Graphics g, RectangleF inner, string text)
        {
            using (var path = TextPath(text))
            {
                var box = path.GetBounds();
                // so groß wie möglich: Ziffern füllen die Höhe, lange Zahlen die Breite
                float scale = System.Math.Min(inner.Height * 0.86f / box.Height, inner.Width * 0.94f / box.Width);
                using (var m = new Matrix())
                {
                    m.Translate(inner.X + inner.Width / 2, inner.Y + inner.Height / 2);
                    m.Scale(scale, scale);
                    m.Translate(-(box.X + box.Width / 2), -(box.Y + box.Height / 2));
                    path.Transform(m);
                }
                using (var shadow = new Pen(Color.FromArgb(190, 0, 0, 0), System.Math.Max(1.6f, inner.Height * 0.14f)) { LineJoin = LineJoin.Round })
                    g.DrawPath(shadow, path);
                g.FillPath(Brushes.White, path);
            }
        }

        private static void Bolt(Graphics g, RectangleF a)
        {
            float cx = a.X + a.Width / 2, cy = a.Y + a.Height / 2, s = a.Height / 2;
            var points = new[]
            {
                new PointF(cx + s * 0.25f, cy - s * 1.05f), new PointF(cx - s * 0.65f, cy + s * 0.15f),
                new PointF(cx - s * 0.05f, cy + s * 0.15f), new PointF(cx - s * 0.25f, cy + s * 1.05f),
                new PointF(cx + s * 0.65f, cy - s * 0.15f), new PointF(cx + s * 0.05f, cy - s * 0.15f),
            };
            g.FillPolygon(Brushes.White, points);
            using (var edge = new Pen(Color.Black, System.Math.Max(1f, s * 0.14f)) { LineJoin = LineJoin.Round })
                g.DrawPolygon(edge, points);
        }

        private static RectangleF Inset(RectangleF r, float d) => new RectangleF(r.X + d, r.Y + d, r.Width - 2 * d, r.Height - 2 * d);

        private static void Fill(Graphics g, Color c, RectangleF r, float radius)
        {
            using (var path = Round(r, radius))
            using (var brush = new SolidBrush(c))
                g.FillPath(brush, path);
        }

        private static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = System.Math.Max(0.5f, System.Math.Min(radius * 2, System.Math.Min(r.Width, r.Height)));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
