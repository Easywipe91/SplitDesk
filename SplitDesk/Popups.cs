using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using MsNotifyIcon = ManagedShell.WindowsTray.NotifyIcon;

namespace SplitDesk;

/// <summary>Grundgerüst für durchsichtige, selbst gezeichnete Popups (Acrylic, abgerundet).</summary>
internal abstract class AcrylicPopup : Form
{
    private Bitmap? _buffer;
    protected float S = 1f;
    protected Font TextFont = new("Segoe UI", 12f, GraphicsUnit.Pixel);
    protected Font GlyphFont = new("Segoe MDL2 Assets", 10f, GraphicsUnit.Pixel);
    private static readonly string GlyphFamily =
        Fx.FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    protected AcrylicPopup()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        AutoScaleMode = AutoScaleMode.None;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque
                 | ControlStyles.ResizeRedraw, true);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST);
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Fx.Acrylic(Handle, true, Color.FromArgb(40, 40, 42), 210);
        Fx.DarkRounded(Handle, true);
    }

    protected void SetScale(float s)
    {
        if (Math.Abs(s - S) < 0.01f && TextFont.Size > 0) return;
        S = s;
        TextFont.Dispose();
        GlyphFont.Dispose();
        var textFamily = Fx.FontExists("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
        TextFont = new Font(textFamily, 12f * s, GraphicsUnit.Pixel);
        GlyphFont = new Font(GlyphFamily, 10f * s, GraphicsUnit.Pixel);
    }

    protected int R(float v) => (int)Math.Round(v * S);

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var size = ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        if (_buffer == null || _buffer.Size != size)
        {
            _buffer?.Dispose();
            _buffer = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        }
        using (var g = Graphics.FromImage(_buffer))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Fx.DrawRound(g, Color.FromArgb(36, 255, 255, 255), new RectangleF(0.5f, 0.5f, size.Width - 1, size.Height - 1), R(8));
            PaintContent(g);
        }
        e.Graphics.CompositingMode = CompositingMode.SourceCopy;
        e.Graphics.DrawImageUnscaled(_buffer, 0, 0);
    }

    protected abstract void PaintContent(Graphics g);
}

/// <summary>Live-Vorschaubilder der Fenster einer App (wie beim Drüberfahren in Windows).</summary>
internal sealed class ThumbnailPopup : AcrylicPopup
{
    private sealed class Item
    {
        public IntPtr Src;
        public IntPtr Thumb;
        public Rectangle Cell, Box, Close;
        public string Title = "";
    }

    private readonly List<Item> _items = new();
    private Bitmap? _icon;
    private int _hover = -1;
    private bool _hoverClose;
    private Rectangle _anchor, _clamp;

    public object? Group { get; private set; }

    public void ShowFor(object group, IReadOnlyList<IntPtr> windows, Bitmap? icon, Rectangle anchor, Rectangle clamp, float s)
    {
        SetScale(s);
        Group = group;
        _icon = icon;
        _anchor = anchor;
        _clamp = clamp;
        ClearThumbs();
        if (!IsHandleCreated) CreateHandle();

        int boxW = R(200), boxH = R(112), pad = R(8), titleH = R(32), gap = R(4);
        int cellW = boxW + 2 * pad, cellH = titleH + boxH + pad;

        foreach (var h in windows.Take(8))
        {
            var it = new Item { Src = h, Title = Win.Title(h) };
            if (Native.DwmRegisterThumbnail(Handle, h, out var thumb) == 0) it.Thumb = thumb;
            _items.Add(it);
        }
        if (_items.Count == 0)
        {
            HideNow();
            return;
        }

        int w = gap + _items.Count * (cellW + gap);
        int hgt = cellH + 2 * gap;
        int x = anchor.Left + anchor.Width / 2 - w / 2;
        x = Math.Max(clamp.Left + R(8), Math.Min(x, clamp.Right - w - R(8)));
        int y = anchor.Top - hgt - R(10);
        Bounds = new Rectangle(x, y, w, hgt);

        for (int i = 0; i < _items.Count; i++)
        {
            var it = _items[i];
            it.Cell = new Rectangle(gap + i * (cellW + gap), gap, cellW, cellH);
            var area = new Rectangle(it.Cell.X + pad, it.Cell.Y + titleH, boxW, boxH);
            it.Close = new Rectangle(it.Cell.Right - pad - R(24), it.Cell.Y + (titleH - R(24)) / 2, R(24), R(24));

            var dest = area;
            if (it.Thumb != IntPtr.Zero && Native.DwmQueryThumbnailSourceSize(it.Thumb, out var src) == 0
                && src.cx > 0 && src.cy > 0)
            {
                double scale = Math.Min((double)area.Width / src.cx, (double)area.Height / src.cy);
                int tw = (int)(src.cx * scale), th = (int)(src.cy * scale);
                dest = new Rectangle(area.X + (area.Width - tw) / 2, area.Y + (area.Height - th) / 2, tw, th);
                var props = new Native.DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = Native.DWM_TNP_RECTDESTINATION | Native.DWM_TNP_VISIBLE | Native.DWM_TNP_SOURCECLIENTAREAONLY,
                    rcDestination = Native.RECT.From(dest),
                    fVisible = true,
                    fSourceClientAreaOnly = false,
                };
                Native.DwmUpdateThumbnailProperties(it.Thumb, ref props);
            }
            it.Box = dest;
        }

        if (!Visible) Show();
        Invalidate();
    }

    /// <summary>Fensterliste hat sich geändert (z. B. Fenster geschlossen).</summary>
    public void UpdateWindows(IReadOnlyList<IntPtr> windows)
    {
        if (!Visible || Group == null) return;
        if (windows.Count == _items.Count && windows.Take(8).SequenceEqual(_items.Select(i => i.Src))) return;
        ShowFor(Group, windows, _icon, _anchor, _clamp, S);
    }

    public void HideNow()
    {
        ClearThumbs();
        Group = null;
        if (Visible) Hide();
    }

    private void ClearThumbs()
    {
        foreach (var it in _items)
            if (it.Thumb != IntPtr.Zero) Native.DwmUnregisterThumbnail(it.Thumb);
        _items.Clear();
        _hover = -1;
        _hoverClose = false;
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        for (int i = 0; i < _items.Count; i++)
        {
            var it = _items[i];
            if (i == _hover) Fx.FillRound(g, Color.FromArgb(26, 255, 255, 255), it.Cell, R(6));

            int titleH = R(32);
            int iconSz = R(16);
            int ix = it.Cell.X + R(10);
            if (_icon != null)
                g.DrawImage(_icon, new Rectangle(ix, it.Cell.Y + (titleH - iconSz) / 2, iconSz, iconSz));
            int textRight = it.Cell.Right - R(8) - (i == _hover ? R(28) : 0);
            var textRect = new RectangleF(ix + iconSz + R(8), it.Cell.Y, textRight - (ix + iconSz + R(8)), titleH);
            g.DrawString(it.Title, TextFont, white, textRect, Fx.LeftEllipsis);

            if (it.Thumb == IntPtr.Zero)
                Fx.FillRound(g, Color.FromArgb(60, 0, 0, 0), it.Box, R(4));

            if (i == _hover)
            {
                if (_hoverClose) Fx.FillRound(g, Color.FromArgb(196, 43, 28), it.Close, R(4));
                g.DrawString("", GlyphFont, white, it.Close, Fx.Center);
            }
        }
    }

    private int HitIndex(Point p, out bool close)
    {
        close = false;
        for (int i = 0; i < _items.Count; i++)
        {
            if (!_items[i].Cell.Contains(p)) continue;
            close = _items[i].Close.Contains(p);
            return i;
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = HitIndex(e.Location, out bool close);
        if (i != _hover || close != _hoverClose)
        {
            _hover = i;
            _hoverClose = close;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        _hoverClose = false;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int i = HitIndex(e.Location, out bool close);
        if (i < 0) return;
        var h = _items[i].Src;
        if (e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && close))
        {
            Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            Win.Activate(h);
            HideNow();
        }
    }
}

/// <summary>Ausgeblendete Tray-Symbole hinter dem Pfeil (wie bei Windows 11).</summary>
internal sealed class TrayFlyout : AcrylicPopup
{
    private readonly TrayHost _tray;
    private readonly List<(MsNotifyIcon icon, Rectangle rect)> _cells = new();
    private readonly ToolTip _tip = new() { InitialDelay = 400, ShowAlways = true };
    private int _hover = -1;
    private Rectangle _anchor;
    private string? _tipText;

    public TrayFlyout(TrayHost tray)
    {
        _tray = tray;
    }

    public void ShowAt(Rectangle anchor, float s)
    {
        SetScale(s);
        _anchor = anchor;
        Rebuild();
        if (!Visible) Show();
    }

    public void RefreshIcons()
    {
        if (Visible) Rebuild();
    }

    private void Rebuild()
    {
        var icons = _tray.Unpinned;
        _cells.Clear();
        int cell = R(40), pad = R(8);
        int cols = Math.Clamp(icons.Count, 1, 5);
        int rows = Math.Max(1, (icons.Count + cols - 1) / cols);
        int w = icons.Count == 0 ? R(200) : pad * 2 + cols * cell;
        int h = icons.Count == 0 ? R(48) : pad * 2 + rows * cell;
        for (int i = 0; i < icons.Count; i++)
            _cells.Add((icons[i], new Rectangle(pad + (i % cols) * cell, pad + (i / cols) * cell, cell, cell)));

        int x = _anchor.Left + _anchor.Width / 2 - w / 2;
        int y = _anchor.Top - h - R(10);
        Bounds = new Rectangle(x, y, w, h);
        _hover = Math.Min(_hover, _cells.Count - 1);
        Invalidate();
    }

    protected override void PaintContent(Graphics g)
    {
        if (_cells.Count == 0)
        {
            using var gray = new SolidBrush(Color.FromArgb(200, 200, 200));
            g.DrawString("Keine weiteren Symbole", TextFont, gray, ClientRectangle, Fx.Center);
            return;
        }
        int sz = R(16);
        for (int i = 0; i < _cells.Count; i++)
        {
            var (icon, r) = _cells[i];
            if (i == _hover) Fx.FillRound(g, Color.FromArgb(26, 255, 255, 255), Rectangle.Inflate(r, -R(2), -R(2)), R(4));
            var img = _tray.Image(icon);
            if (img != null)
                g.DrawImage(img, new Rectangle(r.X + (r.Width - sz) / 2, r.Y + (r.Height - sz) / 2, sz, sz));
        }
    }

    private int HitIndex(Point p)
    {
        for (int i = 0; i < _cells.Count; i++)
            if (_cells[i].rect.Contains(p)) return i;
        return -1;
    }

    private Rectangle ScreenRect(int i) => RectangleToScreen(_cells[i].rect);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = HitIndex(e.Location);
        if (i != _hover)
        {
            if (_hover >= 0 && _hover < _cells.Count) _tray.MouseLeave(_cells[_hover].icon);
            _hover = i;
            if (i >= 0)
            {
                _tray.MouseEnter(_cells[i].icon, ScreenRect(i));
                var text = _cells[i].icon.Title;
                if (text != _tipText)
                {
                    _tipText = text;
                    _tip.SetToolTip(this, string.IsNullOrWhiteSpace(text) ? null : text);
                }
            }
            else
            {
                _tipText = null;
                _tip.SetToolTip(this, null);
            }
            Invalidate();
        }
        else if (i >= 0)
        {
            _tray.MouseMove(_cells[i].icon);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover >= 0 && _hover < _cells.Count) _tray.MouseLeave(_cells[_hover].icon);
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int i = HitIndex(e.Location);
        if (i >= 0) _tray.MouseDown(_cells[i].icon, e.Button, ScreenRect(i));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int i = HitIndex(e.Location);
        if (i >= 0) _tray.MouseUp(_cells[i].icon, e.Button, ScreenRect(i));
    }
}
