using System.Diagnostics;
using System.Globalization;

namespace SplitDesk;

/// <summary>Flyout über der angeklickten Leiste; schließt bei Klick daneben oder Esc.</summary>
internal abstract class BarFlyout : AcrylicPopup
{
    private readonly System.Windows.Forms.Timer _outside = new() { Interval = 60 };
    private bool _armed;
    private DateTime _closedAt = DateTime.MinValue;
    protected Font Big = new("Segoe UI", 14f, GraphicsUnit.Pixel);
    protected Font Glyph16 = new("Segoe MDL2 Assets", 16f, GraphicsUnit.Pixel);

    private static readonly string TextFamily =
        Fx.FontExists("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
    private static readonly string GlyphFamily =
        Fx.FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    protected BarFlyout()
    {
        KeyPreview = true;
        _outside.Tick += (_, _) =>
        {
            bool down = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (!down) { _armed = true; return; }
            if (_armed && !Bounds.Contains(Cursor.Position)) CloseFlyout();
        };
    }

    /// <summary>Gerade erst geschlossen (der Klick auf die Leiste soll dann nicht sofort wieder öffnen).</summary>
    public bool JustClosed => (DateTime.UtcNow - _closedAt).TotalMilliseconds < 350;

    /// <summary>Rechtsbündig über dem Anker platzieren, innerhalb der Hälfte der Leiste.</summary>
    protected void PlaceAbove(Rectangle anchor, int barTop, Rectangle clamp, Size size)
    {
        int x = Math.Max(clamp.Left + R(12), Math.Min(anchor.Right - size.Width, clamp.Right - size.Width - R(12)));
        int y = barTop - size.Height - R(12);
        Bounds = new Rectangle(x, y, size.Width, size.Height);
    }

    /// <summary>Rechtsbündig über dem Anker öffnen, innerhalb der Hälfte der Leiste.</summary>
    protected void ShowAbove(Rectangle anchor, int barTop, Rectangle clamp, Size size)
    {
        PlaceAbove(anchor, barTop, clamp, size);
        _armed = false;
        Show();
        Activate();
        _outside.Start();
        Invalidate();
    }

    protected void ScaleFonts(float s)
    {
        SetScale(s);
        Big.Dispose();
        Glyph16.Dispose();
        Big = new Font(TextFamily, 14f * s, GraphicsUnit.Pixel);
        Glyph16 = new Font(GlyphFamily, MathF.Round(16f * s), GraphicsUnit.Pixel);
    }

    public void CloseFlyout()
    {
        _outside.Stop();
        if (!Visible) return;
        Hide();
        _closedAt = DateTime.UtcNow;
        OnClosed();
    }

    protected virtual void OnClosed() { }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        CloseFlyout();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) CloseFlyout();
    }

    protected static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
    }
}

/// <summary>Netzwerk + Lautstärke + Ausgabegerät (z. B. Lautsprecher ↔ Audio-Interface) direkt über der Leiste.</summary>
internal sealed class SoundFlyout : BarFlyout
{
    private Rectangle _mute, _track, _settings, _quick, _netRow, _netGear;
    private int _volHeadY;
    private Net.Info? _net;
    private (long rx, long tx)? _lastBytes;
    private DateTime _lastBytesAt;
    private string _rate = "";
    private int _pollCount;
    private readonly List<(Audio.Device dev, Rectangle rect)> _devices = new();
    private (float level, bool muted)? _state;
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 300 };
    private bool _dragging;
    private int _hover = -1; // 0 = Stumm, 1 = Einstellungen, 2 = Schnelleinstellungen, 10+ = Gerät

    public SoundFlyout()
    {
        _poll.Tick += (_, _) =>
        {
            if (++_pollCount % 3 == 0) UpdateRate();
            if (_dragging) return;
            var s = Audio.Get();
            if (s != _state) { _state = s; Invalidate(); }
        };
    }

    public void ShowAt(Rectangle anchor, int barTop, Rectangle clamp, float s)
    {
        ScaleFonts(s);
        _state = Audio.Get();
        var devices = Audio.Outputs();
        _net = Net.Current();
        _lastBytes = null;
        _rate = "";
        UpdateRate();
        int w = R(360), pad = R(16), y = pad;

        // Netzwerk
        _netGear = new Rectangle(w - pad - R(32), y - R(4), R(32), R(30));
        y += R(30);
        _netRow = new Rectangle(pad - R(6), y, w - 2 * pad + R(12), R(64));
        y += R(64) + R(12);

        // Lautstärke
        _volHeadY = y;
        y += R(26); // Überschrift
        _mute = new Rectangle(pad, y, R(40), R(40));
        _track = new Rectangle(pad + R(52), y + R(14), w - 2 * pad - R(52) - R(52), R(12));
        y += R(52);

        _devices.Clear();
        if (devices.Count > 0)
        {
            y += R(28); // "Ausgabegerät"
            foreach (var d in devices)
            {
                _devices.Add((d, new Rectangle(pad - R(6), y, w - 2 * pad + R(12), R(36))));
                y += R(38);
            }
        }
        y += R(8);
        int half = (w - 2 * pad - R(8)) / 2;
        _settings = new Rectangle(pad, y, half, R(34));
        _quick = new Rectangle(pad + half + R(8), y, half, R(34));
        y += R(34) + pad;

        ShowAbove(anchor, barTop, clamp, new Size(w, y));
        _poll.Start();
    }

    /// <summary>Aktuelle Übertragungsrate aus der Differenz der Byte-Zähler.</summary>
    private void UpdateRate()
    {
        if (_net is not { NicId.Length: > 0 } net || Net.Bytes(net.NicId) is not { } b) return;
        var now = DateTime.UtcNow;
        if (_lastBytes is { } last)
        {
            double sec = Math.Max(0.1, (now - _lastBytesAt).TotalSeconds);
            _rate = $"↓ {Net.Rate((b.rx - last.rx) / sec)}   ↑ {Net.Rate((b.tx - last.tx) / sec)}";
            Invalidate(_netRow);
        }
        _lastBytes = b;
        _lastBytesAt = now;
    }

    protected override void OnClosed()
    {
        _poll.Stop();
        _dragging = false;
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(170, 170, 175));
        var accent = Fx.AccentLight();
        int pad = R(16);

        // Netzwerk
        g.DrawString(L.T("Netzwerk", "Network"), Big, white, new RectangleF(pad, pad - R(2), Width - 2 * pad - R(40), R(24)), Fx.LeftEllipsis);
        if (_hover == 3) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _netGear, R(4));
        g.DrawString("\uE713", GlyphFont, white, _netGear, Fx.Center);
        {
            var r = _netRow;
            Fx.FillRound(g, Color.FromArgb(_hover == 4 ? 30 : 18, 255, 255, 255), r, R(6));
            string glyph = _net == null ? "\uF384" : _net.Wlan ? "\uE701" : "\uE839";
            g.DrawString(glyph, Glyph16, white, new Rectangle(r.X + R(8), r.Y, R(32), r.Height), Fx.Center);
            int tx = r.X + R(48), tw = r.Width - R(56);
            if (_net == null)
            {
                g.DrawString(L.T("Nicht verbunden", "Not connected"), TextFont, white,
                    new RectangleF(tx, r.Y, tw, r.Height), Fx.LeftEllipsis);
            }
            else
            {
                g.DrawString(_net.Name, TextFont, white, new RectangleF(tx, r.Y + R(6), tw, R(18)), Fx.LeftEllipsis);
                var status = (_net.Internet ? L.T("Verbunden, Internet", "Connected, internet")
                                            : L.T("Verbunden, kein Internet", "Connected, no internet"))
                             + (_net.SpeedBps > 0 ? " · " + Net.Speed(_net.SpeedBps) : "")
                             + (_net.Ip.Length > 0 ? " · " + _net.Ip : "");
                g.DrawString(status, TextFont, gray, new RectangleF(tx, r.Y + R(24), tw, R(18)), Fx.LeftEllipsis);
                if (_rate.Length > 0)
                    g.DrawString(_rate, TextFont, gray, new RectangleF(tx, r.Y + R(42), tw, R(18)), Fx.LeftEllipsis);
            }
        }

        g.DrawString(L.T("Lautstärke", "Volume"), Big, white, new RectangleF(pad, _volHeadY, Width - 2 * pad, R(24)), Fx.LeftEllipsis);

        // Stumm-Knopf
        if (_hover == 0) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _mute, R(4));
        g.DrawString(Audio.Glyph(_state), Glyph16, white, _mute, Fx.Center);

        // Regler
        float level = _state?.level ?? 0f;
        bool muted = _state?.muted ?? true;
        var t = _track;
        var line = new RectangleF(t.X, t.Y + t.Height / 2f - R(2), t.Width, R(4));
        Fx.FillRound(g, Color.FromArgb(90, 255, 255, 255), line, R(2));
        Fx.FillRound(g, muted ? Color.FromArgb(150, 150, 150) : accent, line with { Width = t.Width * level }, R(2));
        float kx = t.X + t.Width * level;
        using (var knob = new SolidBrush(Color.FromArgb(69, 69, 69)))
            g.FillEllipse(knob, kx - R(10), t.Y + t.Height / 2f - R(10), R(20), R(20));
        using (var dot = new SolidBrush(muted ? Color.FromArgb(150, 150, 150) : accent))
            g.FillEllipse(dot, kx - R(5), t.Y + t.Height / 2f - R(5), R(10), R(10));
        g.DrawString(_state == null ? "–" : $"{Math.Round(level * 100)}", Big, white,
            new RectangleF(t.Right + R(8), _mute.Y, R(44), _mute.Height), Fx.Center);

        // Geräte
        if (_devices.Count > 0)
        {
            g.DrawString(L.T("Ausgabegerät", "Output device"), TextFont, gray,
                new RectangleF(pad, _devices[0].rect.Y - R(26), Width - 2 * pad, R(22)), Fx.LeftEllipsis);
            for (int i = 0; i < _devices.Count; i++)
            {
                var (d, r) = _devices[i];
                if (d.IsDefault) Fx.FillRound(g, Color.FromArgb(30, 255, 255, 255), r, R(4));
                else if (_hover == 10 + i) Fx.FillRound(g, Color.FromArgb(18, 255, 255, 255), r, R(4));
                if (d.IsDefault)
                    Fx.FillRound(g, accent, new RectangleF(r.X, r.Y + r.Height / 2f - R(8), R(3), R(16)), R(1.5f));
                g.DrawString("", GlyphFont, white, new Rectangle(r.X + R(10), r.Y, R(20), r.Height), Fx.Center);
                g.DrawString(d.Name, TextFont, white, new RectangleF(r.X + R(40), r.Y, r.Width - R(48), r.Height), Fx.LeftEllipsis);
            }
        }

        Button(g, _settings, "", L.T("Sound-Einstellungen", "Sound settings"), _hover == 1, white);
        Button(g, _quick, "", L.T("Schnelleinstellungen", "Quick settings"), _hover == 2, white);
    }

    private void Button(Graphics g, Rectangle r, string glyph, string text, bool hover, Brush white)
    {
        Fx.FillRound(g, Color.FromArgb(hover ? 34 : 20, 255, 255, 255), r, R(4));
        g.DrawString(glyph, GlyphFont, white, new Rectangle(r.X + R(8), r.Y, R(18), r.Height), Fx.Center);
        g.DrawString(text, TextFont, white, new RectangleF(r.X + R(30), r.Y, r.Width - R(34), r.Height), Fx.LeftEllipsis);
    }

    private int HitIndex(Point p)
    {
        if (_mute.Contains(p)) return 0;
        if (_settings.Contains(p)) return 1;
        if (_quick.Contains(p)) return 2;
        if (_netGear.Contains(p)) return 3;
        if (_netRow.Contains(p)) return 4;
        for (int i = 0; i < _devices.Count; i++) if (_devices[i].rect.Contains(p)) return 10 + i;
        return -1;
    }

    private bool OnTrack(Point p) => Rectangle.Inflate(_track, R(10), R(14)).Contains(p);

    private void SetFromX(int x)
    {
        float level = Math.Clamp((x - _track.X) / (float)_track.Width, 0f, 1f);
        level = (float)Math.Round(level * 100) / 100f;
        Audio.SetLevel(level);
        _state = (level, level <= 0);
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && OnTrack(e.Location))
        {
            _dragging = true;
            Capture = true;
            SetFromX(e.X);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) { SetFromX(e.X); return; }
        int i = HitIndex(e.Location);
        if (i != _hover) { _hover = i; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != -1) { _hover = -1; Invalidate(); }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Audio.Step(e.Delta / 120);
        _state = Audio.Get();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging) { _dragging = false; Capture = false; return; }
        if (e.Button != MouseButtons.Left) return;
        int i = HitIndex(e.Location);
        switch (i)
        {
            case 0:
                Audio.ToggleMute();
                _state = Audio.Get();
                Invalidate();
                break;
            case 1:
                CloseFlyout();
                Open("ms-settings:sound");
                break;
            case 2:
                CloseFlyout();
                Win.Tap(Native.VK_LWIN, (byte)'A');
                break;
            case 3:
            case 4:
                CloseFlyout();
                Open("ms-settings:network");
                break;
            case >= 10 when i - 10 < _devices.Count:
                var dev = _devices[i - 10].dev;
                if (!dev.IsDefault && Audio.SetDefault(dev.Id))
                {
                    Log.Write($"Ausgabegerät: {dev.Name}");
                    for (int k = 0; k < _devices.Count; k++)
                        _devices[k] = (_devices[k].dev with { IsDefault = k == i - 10 }, _devices[k].rect);
                    _state = Audio.Get();
                    Invalidate();
                }
                break;
        }
    }
}

/// <summary>Mitteilungen + Datum + Monatskalender über der angeklickten Leiste.</summary>
internal sealed class CalendarFlyout : BarFlyout
{
    private DateTime _month;
    private Rectangle _prev, _next, _title, _grid, _notify, _clearAll, _notesHead, _notesArea;
    private int _hover = -1; // 0 zurück, 1 vor, 2 Titel, 3 Windows-Mitteilungen, 4 alle löschen, 100+i Karte, 200+i Karte schließen
    private Font _head = new("Segoe UI", 18f, GraphicsUnit.Pixel);
    private Font _bold = new("Segoe UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
    private List<Notes.Note> _notes = new();
    private readonly List<(Rectangle card, Rectangle close)> _cards = new();
    private bool _notesOk;
    private int _scroll;
    private Rectangle _anchor, _clamp;
    private int _barTop;
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 2000 };

    public CalendarFlyout()
    {
        _poll.Tick += async (_, _) =>
        {
            if (!Visible) return;
            var fresh = await Notes.GetAsync();
            if (!fresh.Select(n => n.Id).SequenceEqual(_notes.Select(n => n.Id)))
            {
                _notes = fresh;
                Rebuild();
            }
        };
    }

    public async Task ShowAtAsync(Rectangle anchor, int barTop, Rectangle clamp, float s)
    {
        ScaleFonts(s);
        _head.Dispose();
        _head = new Font(Big.FontFamily, 18f * s, FontStyle.Regular, GraphicsUnit.Pixel);
        _bold.Dispose();
        _bold = new Font(Big.FontFamily, 12f * s, FontStyle.Bold, GraphicsUnit.Pixel);
        _month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        _anchor = anchor;
        _barTop = barTop;
        _clamp = clamp;
        _scroll = 0;

        _notesOk = await Notes.EnsureAccessAsync(ask: true);
        _notes = _notesOk ? await Notes.GetAsync() : new List<Notes.Note>();

        var size = Arrange();
        ShowAbove(anchor, barTop, clamp, size);
        _poll.Start();
    }

    protected override void OnClosed() => _poll.Stop();

    private const int MaxCards = 5;

    private int VisibleCards()
    {
        // Platz bis zum oberen Bildschirmrand begrenzt die Zahl der Karten
        int free = _barTop - _clamp.Top - R(12 + 16 + 34 + 40 + 340 + 50 + 34 + 16 + 40 + 24);
        int fit = Math.Max(1, free / R(82));
        return Math.Min(Math.Min(MaxCards, fit), _notes.Count);
    }

    private Size Arrange()
    {
        int w = R(360), pad = R(16), y = pad;

        // Mitteilungen
        _notesHead = new Rectangle(pad, y, w - 2 * pad, R(28));
        _clearAll = _notes.Count > 0 ? new Rectangle(w - pad - R(110), y, R(110), R(28)) : Rectangle.Empty;
        y += R(34);
        _cards.Clear();
        int visible = VisibleCards();
        _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _notes.Count - visible));
        int areaTop = y;
        if (_notes.Count == 0)
            y += R(40);
        for (int i = 0; i < visible; i++)
        {
            var card = new Rectangle(pad, y, w - 2 * pad, R(76));
            _cards.Add((card, new Rectangle(card.Right - R(32), card.Y + R(6), R(26), R(26))));
            y += R(82);
        }
        _notesArea = new Rectangle(pad, areaTop, w - 2 * pad, Math.Max(R(40), y - areaTop));
        y += R(10); // Trennlinie

        // Kalender
        y += R(34); // heutiges Datum
        _title = new Rectangle(pad, y, w - 2 * pad - R(80), R(32));
        _prev = new Rectangle(w - pad - R(76), y, R(36), R(32));
        _next = new Rectangle(w - pad - R(36), y, R(36), R(32));
        y += R(40);
        int cell = (w - 2 * pad) / 7;
        _grid = new Rectangle(pad, y, cell * 7, cell * 7); // 1 Zeile Wochentage + 6 Wochen
        y += _grid.Height + R(8);
        _notify = new Rectangle(pad, y, w - 2 * pad, R(34));
        y += R(34) + pad;
        return new Size(w, y);
    }

    private void Rebuild()
    {
        var size = Arrange();
        PlaceAbove(_anchor, _barTop, _clamp, size);
        _hover = -1;
        Invalidate();
    }

    private static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        if (d.TotalMinutes < 1) return L.T("Jetzt", "Now");
        if (d.TotalMinutes < 60) return L.T($"vor {(int)d.TotalMinutes} Min.", $"{(int)d.TotalMinutes} min ago");
        var local = t.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("t") : local.ToString("d");
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(150, 150, 155));
        using var light = new SolidBrush(Color.FromArgb(205, 205, 210));
        var accent = Fx.AccentLight();
        var culture = CultureInfo.CurrentCulture;
        int pad = R(16);

        // ---- Mitteilungen ----
        g.DrawString(L.T("Mitteilungen", "Notifications"), Big, white,
            new RectangleF(_notesHead.X, _notesHead.Y, _notesHead.Width - R(110), _notesHead.Height), Fx.LeftEllipsis);
        if (!_clearAll.IsEmpty)
        {
            if (_hover == 4) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _clearAll, R(4));
            using var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            g.DrawString(L.T("Alle löschen", "Clear all"), TextFont, light,
                new RectangleF(_clearAll.X, _clearAll.Y, _clearAll.Width - R(8), _clearAll.Height), right);
        }
        if (_notes.Count == 0)
        {
            g.DrawString(_notesOk ? L.T("Keine neuen Mitteilungen", "No new notifications")
                                  : L.T("Mitteilungen nicht verfügbar (Datenschutz → Benachrichtigungen)",
                                        "Notifications not available (Privacy → Notifications)"),
                TextFont, gray, new RectangleF(_notesArea.X, _notesArea.Y, _notesArea.Width, R(40)), Fx.Center);
        }
        for (int i = 0; i < _cards.Count; i++)
        {
            int ni = _scroll + i;
            if (ni >= _notes.Count) break;
            var n = _notes[ni];
            var (card, close) = _cards[i];
            Fx.FillRound(g, Color.FromArgb(_hover == 100 + i || _hover == 200 + i ? 30 : 18, 255, 255, 255), card, R(6));
            var icon = new Rectangle(card.X + R(10), card.Y + R(10), R(16), R(16));
            if (n.Icon != null) g.DrawImage(n.Icon, icon);
            else g.DrawString("", GlyphFont, white, icon, Fx.Center);
            g.DrawString(n.App, TextFont, gray,
                new RectangleF(icon.Right + R(8), card.Y + R(6), card.Width - R(130), R(24)), Fx.LeftEllipsis);
            if (_hover == 100 + i || _hover == 200 + i)
            {
                if (_hover == 200 + i) Fx.FillRound(g, Color.FromArgb(30, 255, 255, 255), close, R(4));
                g.DrawString("", GlyphFont, white, close, Fx.Center);
            }
            else
            {
                using var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                g.DrawString(Ago(n.Time), TextFont, gray,
                    new RectangleF(card.Right - R(110), card.Y + R(6), R(100), R(24)), right);
            }
            g.DrawString(n.Title, _bold, white,
                new RectangleF(card.X + R(10), card.Y + R(32), card.Width - R(20), R(20)), Fx.LeftEllipsis);
            if (n.Body.Length > 0)
                g.DrawString(n.Body, TextFont, light,
                    new RectangleF(card.X + R(10), card.Y + R(51), card.Width - R(20), R(20)), Fx.LeftEllipsis);
        }
        if (_notes.Count > _cards.Count && _cards.Count > 0)
        {
            var last = _cards[^1].card;
            g.DrawString($"{_scroll + 1}–{_scroll + _cards.Count} / {_notes.Count}", TextFont, gray,
                new RectangleF(last.X, last.Bottom, last.Width, R(8) + R(4)), Fx.Center);
        }

        using (var pen = new Pen(Color.FromArgb(40, 255, 255, 255), Math.Max(1, R(1))))
            g.DrawLine(pen, 0, _notesArea.Bottom + R(4), Width, _notesArea.Bottom + R(4));

        // ---- Kalender ----
        g.DrawString(DateTime.Today.ToString("D", culture), Big, white,
            new RectangleF(pad, _title.Y - R(34), Width - 2 * pad, R(26)), Fx.LeftEllipsis);

        if (_hover == 2) Fx.FillRound(g, Color.FromArgb(18, 255, 255, 255), _title, R(4));
        g.DrawString(_month.ToString("Y", culture), _head, white,
            new RectangleF(_title.X + R(4), _title.Y, _title.Width - R(4), _title.Height), Fx.LeftEllipsis);
        if (_hover == 0) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _prev, R(4));
        if (_hover == 1) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _next, R(4));
        g.DrawString("", GlyphFont, white, _prev, Fx.Center); // nach oben = vorheriger Monat
        g.DrawString("", GlyphFont, white, _next, Fx.Center);

        int cell = _grid.Width / 7;
        var first = culture.DateTimeFormat.FirstDayOfWeek;
        for (int c = 0; c < 7; c++)
        {
            var day = (DayOfWeek)(((int)first + c) % 7);
            var name = culture.DateTimeFormat.GetShortestDayName(day);
            g.DrawString(name, TextFont, white, new Rectangle(_grid.X + c * cell, _grid.Y, cell, cell), Fx.Center);
        }

        int offset = ((int)_month.DayOfWeek - (int)first + 7) % 7;
        var start = _month.AddDays(-offset);
        for (int i = 0; i < 42; i++)
        {
            var d = start.AddDays(i);
            var r = new Rectangle(_grid.X + (i % 7) * cell, _grid.Y + (1 + i / 7) * cell, cell, cell);
            bool inMonth = d.Month == _month.Month;
            if (d == DateTime.Today)
            {
                int sz = (int)(cell * 0.82f);
                using var b = new SolidBrush(accent);
                g.FillEllipse(b, r.X + (cell - sz) / 2f, r.Y + (cell - sz) / 2f, sz, sz);
                using var dark = new SolidBrush(Color.Black);
                g.DrawString(d.Day.ToString(culture), TextFont, dark, r, Fx.Center);
            }
            else
                g.DrawString(d.Day.ToString(culture), TextFont, inMonth ? white : gray, r, Fx.Center);
        }

        Fx.FillRound(g, Color.FromArgb(_hover == 3 ? 34 : 20, 255, 255, 255), _notify, R(4));
        g.DrawString("", GlyphFont, white, new Rectangle(_notify.X + R(8), _notify.Y, R(18), _notify.Height), Fx.Center);
        g.DrawString(L.T("Windows-Mitteilungscenter", "Windows notification center"), TextFont, white,
            new RectangleF(_notify.X + R(30), _notify.Y, _notify.Width - R(34), _notify.Height), Fx.LeftEllipsis);
    }

    private int HitIndex(Point p)
    {
        if (_prev.Contains(p)) return 0;
        if (_next.Contains(p)) return 1;
        if (_title.Contains(p)) return 2;
        if (_notify.Contains(p)) return 3;
        if (_clearAll.Contains(p)) return 4;
        for (int i = 0; i < _cards.Count; i++)
        {
            if (_cards[i].close.Contains(p)) return 200 + i;
            if (_cards[i].card.Contains(p)) return 100 + i;
        }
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
        if (_hover != -1) { _hover = -1; Invalidate(); }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_notesArea.Contains(e.Location) || _notesHead.Contains(e.Location))
        {
            int max = Math.Max(0, _notes.Count - _cards.Count);
            _scroll = Math.Clamp(_scroll + (e.Delta > 0 ? -1 : 1), 0, max);
        }
        else
            _month = _month.AddMonths(e.Delta > 0 ? -1 : 1);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        int hit = HitIndex(e.Location);
        switch (hit)
        {
            case 0: _month = _month.AddMonths(-1); Invalidate(); break;
            case 1: _month = _month.AddMonths(1); Invalidate(); break;
            case 2: _month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1); Invalidate(); break;
            case 3: CloseFlyout(); Win.Tap(Native.VK_LWIN, Native.VK_N); break;
            case 4:
                Notes.Clear();
                _notes.Clear();
                Rebuild();
                break;
            case >= 200 when _scroll + hit - 200 < _notes.Count:
            {
                var n = _notes[_scroll + hit - 200];
                Notes.Remove(n.Id);
                _notes.Remove(n);
                Rebuild();
                break;
            }
            case >= 100 when _scroll + hit - 100 < _notes.Count:
            {
                var n = _notes[_scroll + hit - 100];
                CloseFlyout();
                Notes.Remove(n.Id); // wie bei Windows: angeklickte Mitteilung verschwindet
                Notes.OpenApp(n);
                break;
            }
        }
    }
}
