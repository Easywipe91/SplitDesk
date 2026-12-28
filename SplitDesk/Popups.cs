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
        var textFamily = "Segoe UI";
        TextFont = new Font(textFamily, MathF.Round(12f * s), GraphicsUnit.Pixel);
        GlyphFont = new Font(GlyphFamily, MathF.Round(10f * s), GraphicsUnit.Pixel);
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
        object? pending;
        using (var g = Graphics.FromImage(_buffer))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.None; // ganze Pixel – Symbole bleiben scharf
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.TextContrast = 2; // kräftigere, schärfere Kanten (Standard 4)
            Fx.DrawRound(g, Color.FromArgb(36, 255, 255, 255), new RectangleF(0.5f, 0.5f, size.Width - 1, size.Height - 1), R(8));
            Txt.Begin(g);
            // Ein Zeichenfehler darf nicht das ganze Programm beenden
            try { PaintContent(g); }
            catch (Exception ex) { Log.WriteLimited("paint-" + GetType().Name, $"{GetType().Name} zeichnen: {ex}"); }
            pending = Txt.Take(g);
        }
        Txt.Flush(_buffer, pending);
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

    // Tasten für die Musik (nur, wenn das Programm gerade etwas abspielt)
    private Media.AppSession? _media;
    private Func<string, bool>? _isApp;
    private readonly Rectangle[] _buttons = new Rectangle[3];
    private int _hoverButton = -1;
    private readonly System.Windows.Forms.Timer _mediaTimer = new() { Interval = 1000 };

    // Große Vorschau
    private readonly PeekWindow _peek = new();
    private readonly System.Windows.Forms.Timer _peekTimer = new() { Interval = 500 };
    private IntPtr _bar;
    private bool _peekAllowed;

    // Ziehen von Dateien über die Vorschaubilder
    private DateTime _dragSince;

    public object? Group { get; private set; }

    public ThumbnailPopup()
    {
        _mediaTimer.Tick += (_, _) => _ = RefreshMedia();
        _peekTimer.Tick += (_, _) =>
        {
            _peekTimer.Stop();
            if (Visible && _hover >= 0 && _hover < _items.Count) _peek.ShowFor(_items[_hover].Src, _bar);
        };
    }

    /// <summary>Vorschau einer App öffnen: mit Tasten für ihre Musik und (wenn erlaubt) großer Vorschau.</summary>
    public void Open(object group, IReadOnlyList<IntPtr> windows, Bitmap? icon, Rectangle anchor, Rectangle clamp, float s,
        IntPtr bar, bool peek, Func<string, bool> isApp)
    {
        _bar = bar;
        _peekAllowed = peek;
        _isApp = isApp;
        _media = null;
        ShowFor(group, windows, icon, anchor, clamp, s);
        if (!Visible) return;
        _ = RefreshMedia();
        _mediaTimer.Start();
    }

    private async Task RefreshMedia()
    {
        var (group, isApp) = (Group, _isApp);
        if (!Visible || group == null || isApp == null) return;
        var m = await Media.ForAppAsync(isApp);
        if (!Visible || IsDisposed || !ReferenceEquals(group, Group) || m == _media) return;
        bool layout = m == null != (_media == null);
        _media = m;
        if (layout) ShowFor(group, _items.Select(i => i.Src).ToList(), _icon, _anchor, _clamp, S);
        else Invalidate();
    }

    /// <summary>Bei mehreren Fenstern gehören die Tasten zu dem, das den Titel des Stücks trägt.</summary>
    private int MediaIndex => _media == null ? -1
        : Math.Max(0, _media.Title.Length == 0 ? 0 : _items.FindIndex(i => i.Title.Contains(_media.Title, StringComparison.CurrentCultureIgnoreCase)));

    /// <summary>Datei wird über die Vorschaubilder gezogen. Gibt das Fenster zurück, auf dem lange genug gewartet wurde.</summary>
    public IntPtr DragHover(Point screen)
    {
        int i = HitIndex(PointToClient(screen), out _);
        if (i != _hover)
        {
            _hover = i;
            _dragSince = DateTime.UtcNow;
            Invalidate();
        }
        return i >= 0 && (DateTime.UtcNow - _dragSince).TotalMilliseconds >= 500 ? _items[i].Src : IntPtr.Zero;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _mediaTimer.Dispose();
            _peekTimer.Dispose();
            _peek.Dispose();
        }
        base.Dispose(disposing);
    }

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
        int cellW = boxW + 2 * pad, cellH = titleH + boxH + pad + (_media != null ? R(34) : 0);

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
        if (MediaIndex is >= 0 and var mi)
            for (int b = 0; b < 3; b++)
                _buttons[b] = new Rectangle(_items[mi].Cell.X + (cellW - R(132)) / 2 + b * R(46), _items[mi].Cell.Bottom - R(36), R(40), R(30));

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
        _mediaTimer.Stop();
        _media = null;
        _peekTimer.Stop();
        _peek.HideNow();
        if (Visible) Hide();
    }

    private void ClearThumbs()
    {
        foreach (var it in _items)
            if (it.Thumb != IntPtr.Zero) Native.DwmUnregisterThumbnail(it.Thumb);
        _items.Clear();
        _hover = -1;
        _hoverClose = false;
        _hoverButton = -1;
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
            Txt.Draw(g, it.Title, TextFont, white, textRect, Fx.LeftEllipsis);

            if (it.Thumb == IntPtr.Zero)
                Fx.FillRound(g, Color.FromArgb(60, 0, 0, 0), it.Box, R(4));

            if (i == _hover)
            {
                if (_hoverClose) Fx.FillRound(g, Color.FromArgb(196, 43, 28), it.Close, R(4));
                Txt.Draw(g, "", GlyphFont, white, it.Close, Fx.Center);
            }
        }

        if (_media is not { } m || MediaIndex < 0 || _items.Count == 0) return;
        using var dim = new SolidBrush(Color.FromArgb(90, 255, 255, 255));
        using var glyphs = new Font(GlyphFont.FontFamily, MathF.Round(14f * S), GraphicsUnit.Pixel);
        for (int b = 0; b < 3; b++)
        {
            bool on = ButtonEnabled(b);
            if (b == _hoverButton && on) Fx.FillRound(g, Color.FromArgb(40, 255, 255, 255), _buttons[b], R(4));
            Txt.Draw(g, b == 0 ? "\uE892" : b == 2 ? "\uE893" : m.Playing ? "\uE769" : "\uE768", glyphs, on ? white : dim, _buttons[b], Fx.Center);
        }
    }

    private bool ButtonEnabled(int b) => _media is { } m && (b == 1 || (b == 0 ? m.CanPrev : m.CanNext));

    private int ButtonAt(Point p) => _media == null || _items.Count == 0 ? -1 : Array.FindIndex(_buttons, r => r.Contains(p));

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
        int button = ButtonAt(e.Location);
        bool other = i != _hover;
        if (other || close != _hoverClose || button != _hoverButton)
        {
            _hover = i;
            _hoverClose = close;
            _hoverButton = button;
            Invalidate();
        }
        if (!_peekAllowed || i < 0 || !other) return;
        if (_peek.Visible) _peek.ShowFor(_items[i].Src, _bar); // schon offen: sofort zum nächsten Fenster wechseln
        else
        {
            _peekTimer.Stop();
            _peekTimer.Start();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = _hoverButton = -1;
        _hoverClose = false;
        _peekTimer.Stop();
        _peek.HideNow();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int i = HitIndex(e.Location, out bool close);
        if (i < 0) return;
        if (ButtonAt(e.Location) is >= 0 and var b)
        {
            if (e.Button == MouseButtons.Left && ButtonEnabled(b) && _media is { } m) _ = Press(m.Id, (Media.Command)b);
            return;
        }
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

    private async Task Press(string id, Media.Command cmd)
    {
        await Media.SendAsync(id, cmd);
        await Task.Delay(250); // das Programm meldet den neuen Zustand etwas später
        if (!IsDisposed) await RefreshMedia();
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
            Txt.Draw(g, L.T("Keine weiteren Symbole", "No more icons"), TextFont, gray, ClientRectangle, Fx.Center);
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

/// <summary>Kontextmenü im Windows-11-Stil (abgerundet, dunkel, Symbole links).</summary>
internal sealed class MenuPopup : AcrylicPopup
{
    public sealed class Item
    {
        public string Text = "";
        public string? Glyph;
        public Image? Icon;
        public Action? Click;
        /// <summary>Zweites Menü bei Rechtsklick auf den Eintrag (wie in Windows beim Programmnamen).</summary>
        public List<Item>? Sub;
        public bool Separator;
        public bool Header;
        public bool Bold;
        public Rectangle Bounds;
        public bool Clickable => !Separator && !Header && Click != null;

        public static Item Sep() => new() { Separator = true };
        public static Item Head(string text) => new() { Text = text, Header = true };
    }

    private readonly List<Item> _items = new();
    private readonly System.Windows.Forms.Timer _outside = new() { Interval = 60 };
    private Font _itemFont = new("Segoe UI", 14f, GraphicsUnit.Pixel);
    private Font _bold = new("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel);
    private Font _small = new("Segoe UI", 12f, GraphicsUnit.Pixel);
    private Font _glyph = new("Segoe MDL2 Assets", 16f, GraphicsUnit.Pixel);
    private int _hover = -1;
    private bool _armed;
    private MenuPopup? _child; // zweites Menü
    private readonly MenuPopup? _parent;

    private static readonly string GlyphFamily2 =
        Fx.FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    private static readonly string TextFamily =
        "Segoe UI";

    public MenuPopup() : this(null) { }

    private MenuPopup(MenuPopup? parent)
    {
        _parent = parent;
        KeyPreview = true;
        _outside.Tick += (_, _) =>
        {
            // Klick außerhalb schließt das Menü (falls es nicht aktiviert werden konnte)
            bool down = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (!down) { _armed = true; return; }
            if (_armed && !Bounds.Contains(Cursor.Position)
                && !(_child is { Visible: true } c && c.Bounds.Contains(Cursor.Position))) Close2();
        };
    }

    private (Point screen, int barTop, Rectangle clamp) _place;

    /// <summary>Zählt jedes Öffnen – so erkennt ein später Nachtrag, ob noch dasselbe Menü offen ist.</summary>
    public int Opened { get; private set; }

    /// <summary>Einträge oben ins offene Menü einfügen – so viele, wie auf den Bildschirm passen.</summary>
    public void Prepend(List<Item> items)
    {
        var marked = _hover >= 0 && _hover < _items.Count ? _items[_hover] : null;
        int room = Math.Min(_place.screen.Y, _place.barTop) - _place.clamp.Top - R(24) - Height;
        int Need() => items.Sum(i => i.Separator ? R(9) : i.Header ? R(28) : R(36));
        while (items.Any(i => i.Clickable) && Need() > room)
        {
            items.RemoveAt(items.FindLastIndex(i => i.Clickable));
            // Überschrift ohne Einträge mitnehmen
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i].Header && (i + 1 >= items.Count || !items[i + 1].Clickable)) items.RemoveAt(i);
        }
        if (!items.Any(i => i.Clickable)) return;
        _items.InsertRange(0, items);
        Arrange();
        _hover = marked == null ? -1 : _items.IndexOf(marked);
        Invalidate();
    }

    /// <summary>Menü über dem Punkt öffnen (wie bei der Taskleiste nach oben), innerhalb von "clamp".</summary>
    public void ShowAt(IEnumerable<Item> items, Point screen, int barTop, Rectangle clamp, float s)
    {
        Opened++;
        _place = (screen, barTop, clamp);
        SetScale(s);
        _itemFont.Dispose(); _bold.Dispose(); _small.Dispose(); _glyph.Dispose();
        _itemFont = new Font(TextFamily, MathF.Round(14f * s), GraphicsUnit.Pixel);
        _bold = new Font(TextFamily, MathF.Round(14f * s), FontStyle.Bold, GraphicsUnit.Pixel);
        _small = new Font(TextFamily, MathF.Round(12f * s), GraphicsUnit.Pixel);
        _glyph = new Font(GlyphFamily2, MathF.Round(16f * s), GraphicsUnit.Pixel);

        _items.Clear();
        _items.AddRange(items);
        // doppelte/abschließende Trennlinien entfernen
        while (_items.Count > 0 && _items[^1].Separator) _items.RemoveAt(_items.Count - 1);
        while (_items.Count > 0 && _items[0].Separator) _items.RemoveAt(0);

        Arrange();
        _hover = -1;
        _armed = false;
        _child?.Close2();
        Show();
        if (_parent == null) Activate();
        _outside.Start();
        if (Program.TestMode && _items.FirstOrDefault(i => i.Sub != null) is { } sub)
            Log.Write($"TEST Eintrag={Left + sub.Bounds.X + sub.Bounds.Width / 2},{Top + sub.Bounds.Y + sub.Bounds.Height / 2}");
        Invalidate();
    }

    private void Arrange()
    {
        var (screen, barTop, clamp) = _place;
        int pad = R(4), itemH = R(36), sepH = R(9), headH = R(28);
        int textW;
        using (var g = CreateGraphics())
            textW = _items.Count == 0 ? 0 : (int)Math.Ceiling(_items.Max(i =>
                g.MeasureString(i.Text, i.Header ? _small : i.Bold ? _bold : _itemFont).Width));
        int w = Math.Max(R(220), textW + R(16 + 16 + 12 + 24));
        int y = pad;
        foreach (var it in _items)
        {
            int h = it.Separator ? sepH : it.Header ? headH : itemH;
            it.Bounds = new Rectangle(pad, y, w - 2 * pad, h);
            y += h;
        }
        int hgt = y + pad;

        int x = Math.Max(clamp.Left + R(8), Math.Min(screen.X, clamp.Right - w - R(8)));
        int top = Math.Min(screen.Y, barTop) - hgt - R(8);
        Bounds = new Rectangle(x, Math.Max(clamp.Top + R(8), top), w, hgt);
    }

    private void Close2()
    {
        _outside.Stop();
        _child?.Close2();
        if (Visible) Hide();
    }

    /// <summary>
    /// Zweites Menü am Mauszeiger. Das erste bleibt offen und behält den Fokus (reicht also auch die Tasten weiter) –
    /// so schließt ein Klick woanders hin beide.
    /// </summary>
    private void OpenChild(List<Item> items)
    {
        _child ??= new MenuPopup(this) { Owner = this }; // liegt damit immer über dem ersten
        var at = Cursor.Position;
        _child.ShowAt(items, at with { Y = at.Y + R(8) }, _place.barTop, _place.clamp, S);
        if (Program.TestMode) Log.Write("TEST Untermenü: " + string.Join(" | ", items.Select(i => i.Text)));
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Close2();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x21 /*WM_MOUSEACTIVATE*/ && _parent != null)
        {
            m.Result = (IntPtr)3; // MA_NOACTIVATE
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_child is { Visible: true }) { _child.OnKeyDown(e); return; }
        if (e.KeyCode == Keys.Escape) { Close2(); return; }
        if (e.KeyCode is Keys.Down or Keys.Up)
        {
            int dir = e.KeyCode == Keys.Down ? 1 : -1;
            for (int n = 0, i = _hover; n < _items.Count; n++)
            {
                i = (i + dir + _items.Count) % _items.Count;
                if (_items[i].Clickable) { _hover = i; break; }
            }
            Invalidate();
        }
        if (e.KeyCode == Keys.Enter && _hover >= 0) Run(_hover);
    }

    private void Run(int i)
    {
        var action = _items[i].Click;
        Close2();
        _parent?.Close2();
        try { action?.Invoke(); } catch { }
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(170, 170, 175));
        for (int i = 0; i < _items.Count; i++)
        {
            var it = _items[i];
            var r = it.Bounds;
            if (it.Separator)
            {
                using var pen = new Pen(Color.FromArgb(40, 255, 255, 255), Math.Max(1, R(1)));
                g.DrawLine(pen, r.X - R(4), r.Y + r.Height / 2, r.Right + R(4), r.Y + r.Height / 2);
                continue;
            }
            if (it.Header)
            {
                Txt.Draw(g, it.Text, _small, gray, new RectangleF(r.X + R(12), r.Y, r.Width - R(12), r.Height), Fx.LeftEllipsis);
                continue;
            }
            if (i == _hover) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), r, R(4));

            var iconRect = new Rectangle(r.X + R(12), r.Y + (r.Height - R(16)) / 2, R(16), R(16));
            if (it.Icon != null) g.DrawImage(it.Icon, iconRect);
            else if (it.Glyph != null) Txt.Draw(g, it.Glyph, _glyph, white, Rectangle.Inflate(iconRect, R(4), R(4)), Fx.Center);

            var textRect = new RectangleF(iconRect.Right + R(12), r.Y, r.Right - iconRect.Right - R(20), r.Height);
            Txt.Draw(g, it.Text, it.Bold ? _bold : _itemFont, it.Click != null ? white : gray, textRect, Fx.LeftEllipsis);
        }
    }

    private int HitIndex(Point p)
    {
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].Clickable && _items[i].Bounds.Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = HitIndex(e.Location);
        if (i != _hover) { _hover = i; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int i = HitIndex(e.Location);
        if (i < 0) return;
        // Rechtsklick startet nie etwas
        if (e.Button == MouseButtons.Left) Run(i);
        else if (e.Button == MouseButtons.Right && _items[i].Sub is { Count: > 0 } sub) OpenChild(sub);
    }
}

/// <summary>
/// Auswahl beim Ziehen an den oberen Rand einer Hälfte (wie die Andock-Layouts von Windows 11):
/// ganze Hälfte, linke Spalte, rechte Spalte. Wird während des Ziehens per Mausposition abgefragt.
/// </summary>
internal sealed class SnapPicker : AcrylicPopup
{
    private readonly Rectangle[] _tiles = new Rectangle[3];
    private int _hover = -1;
    private readonly Color _accent = Fx.AccentLight();

    public bool LeftHalf { get; private set; }

    public void ShowFor(Rectangle half, bool leftHalf, float s)
    {
        SetScale(s);
        LeftHalf = leftHalf;
        int tw = R(76), th = R(52), pad = R(10), gap = R(8);
        for (int i = 0; i < 3; i++) _tiles[i] = new Rectangle(pad + i * (tw + gap), pad, tw, th);
        int w = pad * 2 + 3 * tw + 2 * gap, h = pad * 2 + th;
        Bounds = new Rectangle(half.X + (half.Width - w) / 2, half.Y + R(10), w, h);
        _hover = -1;
        if (!Visible) Show();
        Invalidate();
    }

    /// <summary>Kachel unter der Maus (Bildschirmkoordinaten), sonst null.</summary>
    public SlotKind? HitTest(Point screen)
    {
        if (!Visible) return null;
        var p = PointToClient(screen);
        for (int i = 0; i < 3; i++)
            if (Rectangle.Inflate(_tiles[i], R(4), R(8)).Contains(p)) return (SlotKind)i;
        return null;
    }

    public void SetHover(SlotKind? kind)
    {
        int i = kind.HasValue ? (int)kind.Value : -1;
        if (i == _hover) return;
        _hover = i;
        Invalidate();
    }

    protected override void PaintContent(Graphics g)
    {
        for (int i = 0; i < 3; i++)
        {
            var t = _tiles[i];
            bool hot = i == _hover;
            Fx.FillRound(g, Color.FromArgb(hot ? 34 : 14, 255, 255, 255), t, R(6));

            // Miniatur: gefüllter Teil = Ziel
            var inner = Rectangle.Inflate(t, -R(8), -R(8));
            var on = hot ? _accent : Color.FromArgb(205, 205, 210);
            var off = Color.FromArgb(70, 255, 255, 255);
            int half = (inner.Width - R(3)) / 2;
            var leftPart = new Rectangle(inner.X, inner.Y, half, inner.Height);
            var rightPart = new Rectangle(inner.Right - half, inner.Y, half, inner.Height);
            switch ((SlotKind)i)
            {
                case SlotKind.Full:
                    Fx.FillRound(g, on, inner, R(3));
                    break;
                case SlotKind.ColLeft:
                    Fx.FillRound(g, on, leftPart, R(3));
                    Fx.FillRound(g, off, rightPart, R(3));
                    break;
                case SlotKind.ColRight:
                    Fx.FillRound(g, off, leftPart, R(3));
                    Fx.FillRound(g, on, rightPart, R(3));
                    break;
            }
        }
    }
}

/// <summary>
/// Snap Assist: füllt die freie Spalte mit Vorschaubildern der übrigen Fenster.
/// Ein Klick legt das Fenster dorthin; Esc oder Klick daneben schließt.
/// </summary>
internal sealed class SnapAssist : AcrylicPopup
{
    private sealed class Cell
    {
        public IntPtr Src;
        public IntPtr Thumb;
        public Rectangle Bounds, Box;
        public string Title = "";
    }

    private readonly List<Cell> _cells = new();
    private Action<IntPtr>? _pick;
    private int _hover = -1;
    private Rectangle _header;

    private readonly System.Windows.Forms.Timer _outside = new() { Interval = 60 };
    private bool _armed;
    private IntPtr _fgAtShow;

    public SnapAssist()
    {
        KeyPreview = true;
        // Falls Windows uns nicht aktivieren lässt: Klick außerhalb schließt trotzdem
        _outside.Tick += (_, _) =>
        {
            if (!Visible) { _outside.Stop(); return; }
            // Inzwischen ist ein anderes Fenster vorne (z. B. ein Spiel) → nicht darüber stehen bleiben
            var fg = Native.GetForegroundWindow();
            if (fg != Handle && fg != _fgAtShow && fg != IntPtr.Zero) { HideNow(); return; }
            bool down = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (!down) { _armed = true; return; }
            if (_armed && !Bounds.Contains(Cursor.Position)) HideNow();
        };
    }

    public void ShowIn(Rectangle area, IReadOnlyList<IntPtr> windows, Action<IntPtr> pick, float s)
    {
        HideNow();
        SetScale(s);
        _pick = pick;
        Bounds = Rectangle.Inflate(area, -R(10), -R(10));
        if (!IsHandleCreated) CreateHandle();

        int pad = R(16), gap = R(12), titleH = R(28), headerH = R(36);
        _header = new Rectangle(pad, pad, Width - 2 * pad, headerH - R(8));
        int cols = Math.Clamp((Width - 2 * pad + gap) / (R(220) + gap), 1, 3);
        int cellW = (Width - 2 * pad - (cols - 1) * gap) / cols;
        int boxH = (int)(cellW * 0.58);
        int cellH = titleH + boxH + R(10);
        int rows = Math.Max(1, (Height - 2 * pad - headerH + gap) / (cellH + gap));

        int i = 0;
        foreach (var w in windows)
        {
            if (i >= cols * rows) break;
            int col = i % cols, row = i / cols;
            var cell = new Cell
            {
                Src = w,
                Title = Win.Title(w),
                Bounds = new Rectangle(pad + col * (cellW + gap), pad + headerH + row * (cellH + gap), cellW, cellH),
            };
            var area2 = new Rectangle(cell.Bounds.X + R(6), cell.Bounds.Y + titleH, cellW - R(12), boxH);
            cell.Box = area2;
            if (Native.DwmRegisterThumbnail(Handle, w, out var thumb) == 0)
            {
                cell.Thumb = thumb;
                if (Native.DwmQueryThumbnailSourceSize(thumb, out var src) == 0 && src.cx > 0 && src.cy > 0)
                {
                    double sc = Math.Min((double)area2.Width / src.cx, (double)area2.Height / src.cy);
                    int tw = (int)(src.cx * sc), th = (int)(src.cy * sc);
                    cell.Box = new Rectangle(area2.X + (area2.Width - tw) / 2, area2.Y + (area2.Height - th) / 2, tw, th);
                }
                var props = new Native.DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = Native.DWM_TNP_RECTDESTINATION | Native.DWM_TNP_VISIBLE | Native.DWM_TNP_SOURCECLIENTAREAONLY,
                    rcDestination = Native.RECT.From(cell.Box),
                    fVisible = true,
                    fSourceClientAreaOnly = false,
                };
                Native.DwmUpdateThumbnailProperties(thumb, ref props);
            }
            _cells.Add(cell);
            i++;
        }
        if (_cells.Count == 0) return;

        Show();
        Win.ForceActivate(Handle); // sonst verweigert Windows teils den Fokus und Esc käme nicht an
        _fgAtShow = Native.GetForegroundWindow();
        _armed = false;
        _outside.Start();
        Invalidate();
    }

    public void HideNow()
    {
        _outside.Stop();
        foreach (var c in _cells)
            if (c.Thumb != IntPtr.Zero) Native.DwmUnregisterThumbnail(c.Thumb);
        _cells.Clear();
        _hover = -1;
        _pick = null;
        if (Visible) Hide();
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(190, 190, 195));
        Txt.Draw(g, L.T("Fenster für die freie Seite wählen  ·  Esc = schließen", "Choose a window for the free side  ·  Esc = close"), TextFont, gray, _header, Fx.LeftEllipsis);
        for (int i = 0; i < _cells.Count; i++)
        {
            var c = _cells[i];
            if (i == _hover) Fx.FillRound(g, Color.FromArgb(30, 255, 255, 255), c.Bounds, R(6));
            var title = new RectangleF(c.Bounds.X + R(8), c.Bounds.Y, c.Bounds.Width - R(16), R(28));
            Txt.Draw(g, c.Title, TextFont, white, title, Fx.LeftEllipsis);
            if (c.Thumb == IntPtr.Zero) Fx.FillRound(g, Color.FromArgb(60, 0, 0, 0), c.Box, R(4));
        }
    }

    private int HitIndex(Point p)
    {
        for (int i = 0; i < _cells.Count; i++)
            if (_cells[i].Bounds.Contains(p)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = HitIndex(e.Location);
        if (i != _hover) { _hover = i; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int i = HitIndex(e.Location);
        if (i < 0 || e.Button != MouseButtons.Left) return;
        var pick = _pick;
        var w = _cells[i].Src;
        HideNow();
        pick?.Invoke(w);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) HideNow();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        HideNow();
    }
}
