using System.Drawing.Imaging;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.WIC;
using DFontStyle = Vortice.DirectWrite.FontStyle;
using DPixelFormat = Vortice.DCommon.PixelFormat;

namespace SplitDesk;

/// <summary>
/// Text wie bei Windows: Alle Texte eines Puffers werden gesammelt und am Ende mit DirectWrite
/// (über Direct2D) in den Puffer gezeichnet – deutlich schärfer als GDI+ auf halbdurchsichtigem Grund.
/// Klappt DirectWrite nicht, wird wie bisher mit GDI+ gezeichnet.
/// </summary>
internal static class Txt
{
    private sealed record Cmd(string Text, string Family, float Size, bool Bold, bool Italic, Color Color,
                              RectangleF Rect, StringAlignment H, StringAlignment V, bool Ellipsis, bool Wrap);

    private static readonly Dictionary<Graphics, List<Cmd>> Pending = new();
    private static ID2D1Factory? _d2d;
    private static IDWriteFactory? _dw;
    private static IWICImagingFactory? _wic;
    private static bool _broken;
    private static readonly Dictionary<string, (IDWriteTextFormat format, IDWriteInlineObject? sign)> Formats = new();
    private static readonly bool HasVariable = Fx.FontExists("Segoe UI Variable Text");

    private static bool Ready()
    {
        if (_broken) return false;
        if (_d2d != null) return true;
        try
        {
            _d2d = D2D1.D2D1CreateFactory<ID2D1Factory>();
            _dw = DWrite.DWriteCreateFactory<IDWriteFactory>();
            _wic = new IWICImagingFactory();
            return true;
        }
        catch (Exception ex)
        {
            _broken = true;
            Log.Write("DirectWrite nicht verfügbar, Text über GDI+: " + ex.Message);
            return false;
        }
    }

    /// <summary>Puffer-Zeichnen beginnt: Texte für diesen Graphics sammeln.</summary>
    public static void Begin(Graphics g)
    {
        if (Ready()) Pending[g] = new List<Cmd>();
    }

    public static void Draw(Graphics g, string? text, Font font, Brush brush, RectangleF rect, StringFormat? format = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!Pending.TryGetValue(g, out var list) || brush is not SolidBrush sb)
        {
            if (format != null) g.DrawString(text, font, brush, rect, format);
            else g.DrawString(text, font, brush, rect);
            return;
        }
        float px = font.Unit == GraphicsUnit.Pixel ? font.Size : font.SizeInPoints * 96f / 72f;
        bool ellipsis = format != null && format.Trimming is StringTrimming.EllipsisCharacter or StringTrimming.EllipsisWord or StringTrimming.EllipsisPath;
        bool wrap = format == null || (format.FormatFlags & StringFormatFlags.NoWrap) == 0;
        list.Add(new Cmd(text, font.FontFamily.Name, px, font.Bold, font.Italic, sb.Color, rect,
            format?.Alignment ?? StringAlignment.Near, format?.LineAlignment ?? StringAlignment.Near, ellipsis, wrap && !ellipsis));
    }

    public static void Draw(Graphics g, string? text, Font font, Brush brush, Rectangle rect, StringFormat? format = null) =>
        Draw(g, text, font, brush, (RectangleF)rect, format);

    /// <summary>Gesammelte Texte abholen (noch im using-Block des Graphics).</summary>
    public static object? Take(Graphics g) => Pending.Remove(g, out var list) && list.Count > 0 ? list : null;

    /// <summary>Gesammelte Texte in den Puffer zeichnen – nachdem das Graphics freigegeben ist.</summary>
    public static void Flush(Bitmap buffer, object? pending)
    {
        if (pending is not List<Cmd> list) return;
        try
        {
            Render(buffer, list);
        }
        catch (Exception ex)
        {
            _broken = true;
            Log.Write("DirectWrite-Text fehlgeschlagen, ab jetzt GDI+: " + ex.Message);
            using var g = Graphics.FromImage(buffer);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            foreach (var c in list) Fallback(g, c);
        }
    }

    private static void Fallback(Graphics g, Cmd c)
    {
        using var font = new Font(c.Family, c.Size, (c.Bold ? System.Drawing.FontStyle.Bold : 0) | (c.Italic ? System.Drawing.FontStyle.Italic : 0), GraphicsUnit.Pixel);
        using var brush = new SolidBrush(c.Color);
        using var f = new StringFormat { Alignment = c.H, LineAlignment = c.V, Trimming = c.Ellipsis ? StringTrimming.EllipsisCharacter : StringTrimming.None };
        if (!c.Wrap) f.FormatFlags |= StringFormatFlags.NoWrap;
        g.DrawString(c.Text, font, brush, c.Rect, f);
    }

    private static void Render(Bitmap buffer, List<Cmd> list)
    {
        int w = buffer.Width, h = buffer.Height;
        var data = buffer.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try
        {
            uint stride = (uint)data.Stride;
            using var wb = _wic!.CreateBitmapFromMemory((uint)w, (uint)h, Vortice.WIC.PixelFormat.Format32bppPBGRA,
                stride, stride * (uint)h, data.Scan0);
            var props = new RenderTargetProperties(RenderTargetType.Default,
                new DPixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f, 96f, RenderTargetUsage.None, Vortice.Direct2D1.FeatureLevel.Default);
            using var rt = _d2d!.CreateWicBitmapRenderTarget(wb, props);
            rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            rt.BeginDraw();
            foreach (var c in list)
            {
                var (format, sign) = FormatFor(c);
                using var brush = rt.CreateSolidColorBrush(new Vortice.Mathematics.Color4(c.Color.R / 255f, c.Color.G / 255f, c.Color.B / 255f, c.Color.A / 255f));
                rt.DrawText(c.Text, format, new Vortice.Mathematics.Rect(c.Rect.X, c.Rect.Y, c.Rect.Width, c.Rect.Height), brush,
                    DrawTextOptions.Clip | DrawTextOptions.EnableColorFont);
            }
            rt.EndDraw();
            wb.CopyPixels(stride, stride * (uint)h, data.Scan0);
        }
        finally
        {
            buffer.UnlockBits(data);
        }
    }

    private static (IDWriteTextFormat, IDWriteInlineObject?) FormatFor(Cmd c)
    {
        // Windows 11 nutzt „Segoe UI Variable“ – DirectWrite zeichnet sie sauber
        string family = c.Family == "Segoe UI" && HasVariable ? "Segoe UI Variable Text" : c.Family;
        string key = $"{family}|{c.Size}|{c.Bold}|{c.Italic}|{c.H}|{c.V}|{c.Ellipsis}|{c.Wrap}";
        if (Formats.TryGetValue(key, out var f)) return f;

        var format = _dw!.CreateTextFormat(family, c.Bold ? FontWeight.SemiBold : FontWeight.Normal,
            c.Italic ? DFontStyle.Italic : DFontStyle.Normal, FontStretch.Normal, c.Size);
        format.TextAlignment = c.H switch
        {
            StringAlignment.Center => TextAlignment.Center,
            StringAlignment.Far => TextAlignment.Trailing,
            _ => TextAlignment.Leading,
        };
        format.ParagraphAlignment = c.V switch
        {
            StringAlignment.Center => ParagraphAlignment.Center,
            StringAlignment.Far => ParagraphAlignment.Far,
            _ => ParagraphAlignment.Near,
        };
        format.WordWrapping = c.Wrap ? WordWrapping.Wrap : WordWrapping.NoWrap;
        IDWriteInlineObject? sign = null;
        if (c.Ellipsis)
        {
            sign = _dw.CreateEllipsisTrimmingSign(format);
            format.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, sign);
        }
        Formats[key] = (format, sign);
        return (format, sign);
    }
}
