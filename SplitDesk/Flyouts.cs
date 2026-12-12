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
        "Segoe UI";
    private static readonly string GlyphFamily =
        Fx.FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    protected BarFlyout()
    {
        KeyPreview = true;
        _outside.Tick += (_, _) =>
        {
            bool down = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0;
            if (!down) { _armed = true; return; }
            if (_armed && !KeepOpen && !Bounds.Contains(Cursor.Position)) CloseFlyout();
        };
    }

    /// <summary>Gerade erst geschlossen (der Klick auf die Leiste soll dann nicht sofort wieder öffnen).</summary>
    public bool JustClosed => (DateTime.UtcNow - _closedAt).TotalMilliseconds < 350;

    /// <summary>Rechtsbündig über dem Anker platzieren, innerhalb der Hälfte der Leiste.</summary>
    protected void PlaceAbove(Rectangle anchor, int barTop, Rectangle clamp, Size size)
    {
        int want = AlignLeft ? anchor.X - R(8) : anchor.Right - size.Width;
        int x = Math.Max(clamp.Left + R(12), Math.Min(want, clamp.Right - size.Width - R(12)));
        int y = barTop - size.Height - R(12);
        Bounds = new Rectangle(x, y, size.Width, size.Height);
    }

    /// <summary>Rechtsbündig über dem Anker öffnen, innerhalb der Hälfte der Leiste.</summary>
    protected void ShowAbove(Rectangle anchor, int barTop, Rectangle clamp, Size size)
    {
        PlaceAbove(anchor, barTop, clamp, size);
        _armed = false;
        Show();
        Win.ForceActivate(Handle);
        _outside.Start();
        Invalidate();
    }

    protected void ScaleFonts(float s)
    {
        SetScale(s);
        Big.Dispose();
        Glyph16.Dispose();
        Big = new Font(TextFamily, MathF.Round(14f * s), GraphicsUnit.Pixel);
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

    /// <summary>Links bündig am Anker statt rechtsbündig (Startmenü).</summary>
    protected virtual bool AlignLeft => false;

    protected virtual void OnClosed() { }

    /// <summary>z. B. während ein Kontextmenü des Flyouts offen ist.</summary>
    protected virtual bool KeepOpen => false;

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!KeepOpen) CloseFlyout();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) CloseFlyout();
    }

    protected static void Open(string target)
    {
        Win.Open(target);
    }
}

/// <summary>
/// Medien + Netzwerk + Lautstärke (gesamt und pro App) + Ausgabegerät direkt über der Leiste.
/// </summary>
internal sealed class SoundFlyout : BarFlyout
{
    private const int MaxApps = 6;

    private Rectangle _anchor, _clamp;
    private int _barTop;

    // Medien
    private Media.Info? _media;
    private Rectangle _mediaCard, _mPrev, _mPlay, _mNext;

    // Netzwerk
    private Rectangle _netRow, _netGear;
    private Net.Info? _net;
    private (long rx, long tx)? _lastBytes;
    private DateTime _lastBytesAt;
    private string _rate = "";

    // Netzlaufwerke
    private List<Net.Drive> _drives = new();
    private bool _drivesOpen;
    private Rectangle _drivesBtn;
    private readonly List<Rectangle> _driveRects = new();

    // Helligkeit (DDC/CI)
    private Rectangle _brightIcon, _brightTrack;

    // Lautstärke
    private int _volHeadY, _appsHeadY, _devHeadY;
    private Rectangle _mute, _track, _settings, _quick;
    private (float level, bool muted)? _state;
    private List<Audio.AppVolume> _apps = new();
    private readonly List<(Rectangle icon, Rectangle track)> _appRows = new();
    private readonly Dictionary<string, Bitmap?> _appIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Audio.Device dev, Rectangle rect)> _devices = new();

    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 300 };
    private int _pollCount;
    private int _drag = int.MinValue; // -2 = Helligkeit, -1 = Gesamtlautstärke, 0.. = App
    private int _hover = -1;          // 0 Stumm, 1 Sound-Einst., 2 Schnelleinst., 3 Zahnrad, 4 Netzwerk,
                                      // 5 zurück, 6 Play, 7 weiter, 8 Medienkarte, 10+ Gerät, 100+ App-Symbol

    public SoundFlyout()
    {
        Brightness.Changed += () =>
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke(new Action(() => { if (Visible && _drag != -2) Rebuild(); })); } catch { }
        };
        _poll.Tick += async (_, _) =>
        {
            _pollCount++;
            if (_pollCount % 3 == 0) UpdateRate();
            if (_drag != int.MinValue) return;
            var st = Audio.Get();
            if (st != _state) { _state = st; Invalidate(); }
            if (_pollCount % 3 == 0) RefreshApps();
            if (_pollCount % 4 == 0) await RefreshMedia();
        };
    }

    public async Task ShowAtAsync(Rectangle anchor, int barTop, Rectangle clamp, float s)
    {
        ScaleFonts(s);
        _anchor = anchor;
        _barTop = barTop;
        _clamp = clamp;
        _state = Audio.Get();
        _apps = Audio.Apps();
        _media = await Media.GetAsync();
        _net = Net.Current();
        _drives = new(); // Netzlaufwerke haben jetzt ein eigenes Symbol in der Taskleiste
        Brightness.RefreshAsync();
        _lastBytes = null;
        _rate = "";
        UpdateRate();
        ShowAbove(anchor, barTop, clamp, Arrange(Audio.Outputs()));
        _poll.Start();
    }

    private Size Arrange(List<Audio.Device> devices)
    {
        int w = R(360), pad = R(16), y = pad;

        // Medien
        if (_media != null)
        {
            _mediaCard = new Rectangle(pad - R(6), y, w - 2 * pad + R(12), R(84));
            int cx = _mediaCard.Right - R(10) - R(3 * 34);
            _mPrev = new Rectangle(cx, _mediaCard.Y + R(44), R(34), R(32));
            _mPlay = new Rectangle(cx + R(34), _mediaCard.Y + R(44), R(34), R(32));
            _mNext = new Rectangle(cx + R(68), _mediaCard.Y + R(44), R(34), R(32));
            y += R(84) + R(14);
        }
        else _mediaCard = _mPrev = _mPlay = _mNext = Rectangle.Empty;

        // Netzwerk
        _netGear = new Rectangle(w - pad - R(32), y - R(4), R(32), R(30));
        _netHeadY = y;
        y += R(30);
        _netRow = new Rectangle(pad - R(6), y, w - 2 * pad + R(12), R(64));
        y += R(64) + R(6);

        // Netzlaufwerke (aufklappbar)
        _driveRects.Clear();
        if (_drives.Count > 0)
        {
            _drivesBtn = new Rectangle(pad - R(6), y, w - 2 * pad + R(12), R(32));
            y += R(34);
            if (_drivesOpen)
                foreach (var _ in _drives)
                {
                    _driveRects.Add(new Rectangle(pad + R(10), y, w - 2 * pad - R(10), R(32)));
                    y += R(33);
                }
        }
        else _drivesBtn = Rectangle.Empty;
        y += R(8);

        // Helligkeit
        if (Brightness.Supported == true)
        {
            _brightIcon = new Rectangle(pad, y, R(40), R(40));
            _brightTrack = new Rectangle(pad + R(52), y + R(14), w - 2 * pad - R(52) - R(52), R(12));
            y += R(46);
        }
        else _brightIcon = _brightTrack = Rectangle.Empty;

        // Gesamtlautstärke
        _volHeadY = y;
        y += R(26);
        _mute = new Rectangle(pad, y, R(40), R(40));
        _track = new Rectangle(pad + R(52), y + R(14), w - 2 * pad - R(52) - R(52), R(12));
        y += R(48);

        // Apps
        _appRows.Clear();
        if (_apps.Count > 0)
        {
            _appsHeadY = y;
            y += R(26);
            foreach (var _ in _apps.Take(MaxApps))
            {
                var icon = new Rectangle(pad + R(4), y + R(4), R(28), R(28));
                var track = new Rectangle(pad + R(140), y + R(12), w - 2 * pad - R(140) - R(44), R(12));
                _appRows.Add((icon, track));
                y += R(36);
            }
            y += R(6);
        }

        // Ausgabegeräte
        _devices.Clear();
        if (devices.Count > 0)
        {
            _devHeadY = y;
            y += R(26);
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
        return new Size(w, y);
    }

    private int _netHeadY;

    private void Rebuild()
    {
        if (!Visible) return;
        PlaceAbove(_anchor, _barTop, _clamp, Arrange(_devices.Select(d => d.dev).ToList()));
        _hover = -1;
        Invalidate();
    }

    private void RefreshApps()
    {
        var apps = Audio.Apps();
        bool sameRows = apps.Count == _apps.Count && apps.Select(a => a.Pid).SequenceEqual(_apps.Select(a => a.Pid));
        _apps = apps;
        if (sameRows) Invalidate();
        else Rebuild();
    }

    private async Task RefreshMedia()
    {
        var m = await Media.GetAsync();
        bool had = _media != null, has = m != null;
        _media = m;
        if (had != has) Rebuild();
        else Invalidate();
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
        _drag = int.MinValue;
    }

    private Bitmap? AppIcon(Audio.AppVolume a)
    {
        if (a.ExePath == null) return null;
        if (!_appIcons.TryGetValue(a.ExePath, out var bmp))
            _appIcons[a.ExePath] = bmp = WinShell.FileIcon(a.ExePath, 32);
        return bmp;
    }

    private void DrawSlider(Graphics g, Rectangle t, float level, bool muted)
    {
        var accent = Fx.AccentLight();
        var line = new RectangleF(t.X, t.Y + t.Height / 2f - R(2), t.Width, R(4));
        Fx.FillRound(g, Color.FromArgb(90, 255, 255, 255), line, R(2));
        var col = muted ? Color.FromArgb(150, 150, 150) : accent;
        Fx.FillRound(g, col, line with { Width = t.Width * level }, R(2));
        float kx = t.X + t.Width * level;
        using (var knob = new SolidBrush(Color.FromArgb(69, 69, 69)))
            g.FillEllipse(knob, kx - R(10), t.Y + t.Height / 2f - R(10), R(20), R(20));
        using (var dot = new SolidBrush(col))
            g.FillEllipse(dot, kx - R(5), t.Y + t.Height / 2f - R(5), R(10), R(10));
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(170, 170, 175));
        int pad = R(16);

        // ---- Medien ----
        if (_media is { } m)
        {
            var c = _mediaCard;
            Fx.FillRound(g, Color.FromArgb(_hover == 8 ? 30 : 20, 255, 255, 255), c, R(6));
            var cov = new Rectangle(c.X + R(10), c.Y + R(10), R(64), R(64));
            if (m.Cover != null)
            {
                var old = g.InterpolationMode;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(m.Cover, cov);
                g.InterpolationMode = old;
            }
            else
            {
                Fx.FillRound(g, Color.FromArgb(40, 255, 255, 255), cov, R(4));
                Txt.Draw(g, "", Glyph16, white, cov, Fx.Center);
            }
            int tx = cov.Right + R(12), tw = c.Right - R(10) - tx;
            Txt.Draw(g, m.Title, TextFont, white, new RectangleF(tx, c.Y + R(10), tw, R(18)), Fx.LeftEllipsis);
            var sub = m.App.Length > 0 && m.Artist.Length > 0 ? $"{m.Artist} · {m.App}" : m.Artist + m.App;
            Txt.Draw(g, sub, TextFont, gray, new RectangleF(tx, c.Y + R(28), tw, R(18)), Fx.LeftEllipsis);
            void Btn(Rectangle r, string glyph, bool hover, bool enabled)
            {
                if (hover && enabled) Fx.FillRound(g, Color.FromArgb(30, 255, 255, 255), r, R(4));
                using var b = new SolidBrush(enabled ? Color.White : Color.FromArgb(110, 110, 115));
                Txt.Draw(g, glyph, GlyphFont, b, r, Fx.Center);
            }
            Btn(_mPrev, "", _hover == 5, m.CanPrev);
            Btn(_mPlay, m.Playing ? "" : "", _hover == 6, true);
            Btn(_mNext, "", _hover == 7, m.CanNext);
        }

        // ---- Netzwerk ----
        Txt.Draw(g, L.T("Netzwerk", "Network"), Big, white, new RectangleF(pad, _netHeadY - R(2), Width - 2 * pad - R(40), R(24)), Fx.LeftEllipsis);
        if (_hover == 3) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _netGear, R(4));
        Txt.Draw(g, "", GlyphFont, white, _netGear, Fx.Center);
        {
            var r = _netRow;
            Fx.FillRound(g, Color.FromArgb(_hover == 4 ? 30 : 18, 255, 255, 255), r, R(6));
            string glyph = _net == null ? "" : _net.Wlan ? "" : "";
            Txt.Draw(g, glyph, Glyph16, white, new Rectangle(r.X + R(8), r.Y, R(32), r.Height), Fx.Center);
            int tx = r.X + R(48), tw = r.Width - R(56);
            if (_net == null)
                Txt.Draw(g, L.T("Nicht verbunden", "Not connected"), TextFont, white, new RectangleF(tx, r.Y, tw, r.Height), Fx.LeftEllipsis);
            else
            {
                Txt.Draw(g, _net.Name, TextFont, white, new RectangleF(tx, r.Y + R(6), tw, R(18)), Fx.LeftEllipsis);
                var status = (_net.Internet ? L.T("Verbunden, Internet", "Connected, internet")
                                            : L.T("Verbunden, kein Internet", "Connected, no internet"))
                             + (_net.SpeedBps > 0 ? " · " + Net.Speed(_net.SpeedBps) : "")
                             + (_net.Ip.Length > 0 ? " · " + _net.Ip : "");
                Txt.Draw(g, status, TextFont, gray, new RectangleF(tx, r.Y + R(24), tw, R(18)), Fx.LeftEllipsis);
                if (_rate.Length > 0)
                    Txt.Draw(g, _rate, TextFont, gray, new RectangleF(tx, r.Y + R(42), tw, R(18)), Fx.LeftEllipsis);
            }
        }

        // ---- Netzlaufwerke ----
        if (!_drivesBtn.IsEmpty)
        {
            Fx.FillRound(g, Color.FromArgb(_hover == 9 ? 30 : 18, 255, 255, 255), _drivesBtn, R(6));
            Txt.Draw(g, "\uE8CE", GlyphFont, white, new Rectangle(_drivesBtn.X + R(8), _drivesBtn.Y, R(32), _drivesBtn.Height), Fx.Center);
            Txt.Draw(g, L.T($"Netzlaufwerke ({_drives.Count})", $"Network drives ({_drives.Count})"), TextFont, white,
                new RectangleF(_drivesBtn.X + R(48), _drivesBtn.Y, _drivesBtn.Width - R(80), _drivesBtn.Height), Fx.LeftEllipsis);
            Txt.Draw(g, _drivesOpen ? "\uE70E" : "\uE70D", GlyphFont, white,
                new Rectangle(_drivesBtn.Right - R(30), _drivesBtn.Y, R(24), _drivesBtn.Height), Fx.Center);
            for (int i = 0; i < _driveRects.Count && i < _drives.Count; i++)
            {
                var r = _driveRects[i];
                var d = _drives[i];
                if (_hover == 50 + i) Fx.FillRound(g, Color.FromArgb(24, 255, 255, 255), r, R(4));
                Txt.Draw(g, d.Letter + ":", TextFont, white, new Rectangle(r.X + R(6), r.Y, R(26), r.Height), Fx.LeftEllipsis);
                Txt.Draw(g, d.Name, TextFont, white, new RectangleF(r.X + R(36), r.Y, r.Width - R(42), r.Height), Fx.LeftEllipsis);
            }
        }

        // ---- Helligkeit ----
        if (!_brightTrack.IsEmpty)
        {
            if (_hover == 11000) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _brightIcon, R(4));
            Txt.Draw(g, "\uE706", Glyph16, white, _brightIcon, Fx.Center);
            int lvl = Math.Max(0, Brightness.Level);
            DrawSlider(g, _brightTrack, lvl / 100f, false);
            Txt.Draw(g, Brightness.Level < 0 ? "–" : $"{lvl}", Big, white,
                new RectangleF(_brightTrack.Right + R(8), _brightIcon.Y, R(44), _brightIcon.Height), Fx.Center);
        }

        // ---- Gesamtlautstärke ----
        Txt.Draw(g, L.T("Lautstärke", "Volume"), Big, white, new RectangleF(pad, _volHeadY, Width - 2 * pad, R(24)), Fx.LeftEllipsis);
        if (_hover == 0) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _mute, R(4));
        Txt.Draw(g, Audio.Glyph(_state), Glyph16, white, _mute, Fx.Center);
        float level = _state?.level ?? 0f;
        DrawSlider(g, _track, level, _state?.muted ?? true);
        Txt.Draw(g, _state == null ? "–" : $"{Math.Round(level * 100)}", Big, white,
            new RectangleF(_track.Right + R(8), _mute.Y, R(44), _mute.Height), Fx.Center);

        // ---- Apps ----
        if (_appRows.Count > 0)
        {
            Txt.Draw(g, L.T("Apps", "Apps"), TextFont, gray, new RectangleF(pad, _appsHeadY, Width - 2 * pad, R(22)), Fx.LeftEllipsis);
            for (int i = 0; i < _appRows.Count && i < _apps.Count; i++)
            {
                var a = _apps[i];
                var (icon, track) = _appRows[i];
                if (_hover == 100 + i) Fx.FillRound(g, Color.FromArgb(26, 255, 255, 255), Rectangle.Inflate(icon, R(4), R(4)), R(4));
                var ib = AppIcon(a);
                var inner = Rectangle.Inflate(icon, -R(4), -R(4));
                if (ib != null) g.DrawImage(ib, inner);
                else Txt.Draw(g, a.Pid == 0 ? "" : "", GlyphFont, white, icon, Fx.Center);
                if (a.Muted)
                {
                    using var bg = new SolidBrush(Color.FromArgb(200, 40, 40, 44));
                    var badge = new Rectangle(icon.Right - R(12), icon.Bottom - R(12), R(14), R(14));
                    g.FillEllipse(bg, badge);
                    using var small = new Font(GlyphFont.FontFamily, MathF.Round(9f * S), GraphicsUnit.Pixel);
                    Txt.Draw(g, "", small, white, badge, Fx.Center);
                }
                Txt.Draw(g, a.Name, TextFont, a.Muted ? gray : white,
                    new RectangleF(icon.Right + R(10), icon.Y, track.X - icon.Right - R(20), icon.Height), Fx.LeftEllipsis);
                DrawSlider(g, track, a.Level, a.Muted);
                Txt.Draw(g, $"{Math.Round(a.Level * 100)}", TextFont, a.Muted ? gray : white,
                    new RectangleF(track.Right + R(6), icon.Y, R(38), icon.Height), Fx.Center);
            }
        }

        // ---- Geräte ----
        if (_devices.Count > 0)
        {
            var accent = Fx.AccentLight();
            Txt.Draw(g, L.T("Ausgabegerät", "Output device"), TextFont, gray,
                new RectangleF(pad, _devHeadY, Width - 2 * pad, R(22)), Fx.LeftEllipsis);
            for (int i = 0; i < _devices.Count; i++)
            {
                var (d, r) = _devices[i];
                if (d.IsDefault) Fx.FillRound(g, Color.FromArgb(30, 255, 255, 255), r, R(4));
                else if (_hover == 10 + i) Fx.FillRound(g, Color.FromArgb(18, 255, 255, 255), r, R(4));
                if (d.IsDefault)
                    Fx.FillRound(g, accent, new RectangleF(r.X, r.Y + r.Height / 2f - R(8), R(3), R(16)), R(1.5f));
                Txt.Draw(g, "", GlyphFont, white, new Rectangle(r.X + R(10), r.Y, R(20), r.Height), Fx.Center);
                Txt.Draw(g, d.Name, TextFont, white, new RectangleF(r.X + R(40), r.Y, r.Width - R(48), r.Height), Fx.LeftEllipsis);
            }
        }

        Button(g, _settings, "", L.T("Sound-Einstellungen", "Sound settings"), _hover == 1, white);
        Button(g, _quick, "", L.T("Schnelleinstellungen", "Quick settings"), _hover == 2, white);
    }

    private void Button(Graphics g, Rectangle r, string glyph, string text, bool hover, Brush white)
    {
        Fx.FillRound(g, Color.FromArgb(hover ? 34 : 20, 255, 255, 255), r, R(4));
        Txt.Draw(g, glyph, GlyphFont, white, new Rectangle(r.X + R(8), r.Y, R(18), r.Height), Fx.Center);
        Txt.Draw(g, text, TextFont, white, new RectangleF(r.X + R(30), r.Y, r.Width - R(34), r.Height), Fx.LeftEllipsis);
    }

    private int HitIndex(Point p)
    {
        if (_mute.Contains(p)) return 0;
        if (_settings.Contains(p)) return 1;
        if (_quick.Contains(p)) return 2;
        if (_netGear.Contains(p)) return 3;
        if (_drivesBtn.Contains(p)) return 9;
        for (int i = 0; i < _driveRects.Count; i++) if (_driveRects[i].Contains(p)) return 50 + i;
        if (_netRow.Contains(p)) return 4;
        if (_media != null)
        {
            if (_mPrev.Contains(p)) return 5;
            if (_mPlay.Contains(p)) return 6;
            if (_mNext.Contains(p)) return 7;
            if (_mediaCard.Contains(p)) return 8;
        }
        for (int i = 0; i < _devices.Count; i++) if (_devices[i].rect.Contains(p)) return 10 + i;
        for (int i = 0; i < _appRows.Count; i++) if (Rectangle.Inflate(_appRows[i].icon, R(4), R(4)).Contains(p)) return 100 + i;
        return -1;
    }

    /// <summary>Welcher Regler liegt unter dem Punkt? -1 = gesamt, 0.. = App, int.MinValue = keiner.</summary>
    private int SliderAt(Point p)
    {
        if (!_brightTrack.IsEmpty && Rectangle.Inflate(_brightTrack, R(10), R(14)).Contains(p)) return -2;
        if (Rectangle.Inflate(_track, R(10), R(14)).Contains(p)) return -1;
        for (int i = 0; i < _appRows.Count; i++)
            if (Rectangle.Inflate(_appRows[i].track, R(10), R(10)).Contains(p)) return i;
        return int.MinValue;
    }

    private void SetFromX(int slider, int x)
    {
        var t = slider == -2 ? _brightTrack : slider == -1 ? _track : _appRows[slider].track;
        float level = Math.Clamp((x - t.X) / (float)t.Width, 0f, 1f);
        level = (float)Math.Round(level * 100) / 100f;
        if (slider == -2)
        {
            Brightness.Set((int)Math.Round(level * 100));
        }
        else if (slider == -1)
        {
            Audio.SetLevel(level);
            _state = (level, level <= 0);
        }
        else if (slider < _apps.Count)
        {
            var a = _apps[slider];
            Audio.SetAppLevel(a.Pid, level);
            _apps[slider] = a with { Level = level, Muted = level <= 0 && a.Muted };
        }
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int s = SliderAt(e.Location);
        if (s == int.MinValue) return;
        _drag = s;
        Capture = true;
        SetFromX(s, e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != int.MinValue) { SetFromX(_drag, e.X); return; }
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
        int s = SliderAt(e.Location);
        if (s == -2 || _brightIcon.Contains(e.Location))
        {
            Brightness.Set(Math.Max(0, Brightness.Level) + (e.Delta > 0 ? 5 : -5));
            Invalidate();
            return;
        }
        if (s >= 0 && s < _apps.Count)
        {
            var a = _apps[s];
            float level = Math.Clamp((float)Math.Round(a.Level * 50 + e.Delta / 120) / 50f, 0f, 1f);
            Audio.SetAppLevel(a.Pid, level);
            _apps[s] = a with { Level = level };
        }
        else
        {
            Audio.Step(e.Delta / 120);
            _state = Audio.Get();
        }
        Invalidate();
    }

    protected override async void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_drag != int.MinValue) { _drag = int.MinValue; Capture = false; return; }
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
            case 9:
                _drivesOpen = !_drivesOpen;
                Rebuild();
                break;
            case >= 50 and < 100 when i - 50 < _drives.Count:
                CloseFlyout();
                Open(_drives[i - 50].Letter + ":\\");
                break;
            case 5:
                await Media.PreviousAsync();
                await Task.Delay(250);
                await RefreshMedia();
                break;
            case 6:
                if (_media != null) _media = _media with { Playing = !_media.Playing };
                Invalidate();
                await Media.PlayPauseAsync();
                break;
            case 7:
                await Media.NextAsync();
                await Task.Delay(250);
                await RefreshMedia();
                break;
            case >= 100 when i - 100 < _apps.Count:
            {
                var a = _apps[i - 100];
                Audio.SetAppMute(a.Pid, !a.Muted);
                _apps[i - 100] = a with { Muted = !a.Muted };
                Invalidate();
                break;
            }
            case >= 10 when i - 10 < _devices.Count:
                var dev = _devices[i - 10].dev;
                if (!dev.IsDefault && Audio.SetDefault(dev.Id))
                {
                    Log.Write($"Ausgabegerät: {dev.Name}");
                    for (int k = 0; k < _devices.Count; k++)
                        _devices[k] = (_devices[k].dev with { IsDefault = k == i - 10 }, _devices[k].rect);
                    _state = Audio.Get();
                    _apps = Audio.Apps();
                    Rebuild();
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
        _head = new Font(Big.FontFamily, MathF.Round(18f * s), FontStyle.Regular, GraphicsUnit.Pixel);
        _bold.Dispose();
        _bold = new Font(Big.FontFamily, MathF.Round(12f * s), FontStyle.Bold, GraphicsUnit.Pixel);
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
        Txt.Draw(g, L.T("Mitteilungen", "Notifications"), Big, white,
            new RectangleF(_notesHead.X, _notesHead.Y, _notesHead.Width - R(110), _notesHead.Height), Fx.LeftEllipsis);
        if (!_clearAll.IsEmpty)
        {
            if (_hover == 4) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _clearAll, R(4));
            using var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            Txt.Draw(g, L.T("Alle löschen", "Clear all"), TextFont, light,
                new RectangleF(_clearAll.X, _clearAll.Y, _clearAll.Width - R(8), _clearAll.Height), right);
        }
        if (_notes.Count == 0)
        {
            Txt.Draw(g, _notesOk ? L.T("Keine neuen Mitteilungen", "No new notifications")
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
            else Txt.Draw(g, "", GlyphFont, white, icon, Fx.Center);
            Txt.Draw(g, n.App, TextFont, gray,
                new RectangleF(icon.Right + R(8), card.Y + R(6), card.Width - R(130), R(24)), Fx.LeftEllipsis);
            if (_hover == 100 + i || _hover == 200 + i)
            {
                if (_hover == 200 + i) Fx.FillRound(g, Color.FromArgb(30, 255, 255, 255), close, R(4));
                Txt.Draw(g, "", GlyphFont, white, close, Fx.Center);
            }
            else
            {
                using var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                Txt.Draw(g, Ago(n.Time), TextFont, gray,
                    new RectangleF(card.Right - R(110), card.Y + R(6), R(100), R(24)), right);
            }
            Txt.Draw(g, n.Title, _bold, white,
                new RectangleF(card.X + R(10), card.Y + R(32), card.Width - R(20), R(20)), Fx.LeftEllipsis);
            if (n.Body.Length > 0)
                Txt.Draw(g, n.Body, TextFont, light,
                    new RectangleF(card.X + R(10), card.Y + R(51), card.Width - R(20), R(20)), Fx.LeftEllipsis);
        }
        if (_notes.Count > _cards.Count && _cards.Count > 0)
        {
            var last = _cards[^1].card;
            Txt.Draw(g, $"{_scroll + 1}–{_scroll + _cards.Count} / {_notes.Count}", TextFont, gray,
                new RectangleF(last.X, last.Bottom, last.Width, R(8) + R(4)), Fx.Center);
        }

        using (var pen = new Pen(Color.FromArgb(40, 255, 255, 255), Math.Max(1, R(1))))
            g.DrawLine(pen, 0, _notesArea.Bottom + R(4), Width, _notesArea.Bottom + R(4));

        // ---- Kalender ----
        Txt.Draw(g, DateTime.Today.ToString("D", culture), Big, white,
            new RectangleF(pad, _title.Y - R(34), Width - 2 * pad, R(26)), Fx.LeftEllipsis);

        if (_hover == 2) Fx.FillRound(g, Color.FromArgb(18, 255, 255, 255), _title, R(4));
        Txt.Draw(g, _month.ToString("Y", culture), _head, white,
            new RectangleF(_title.X + R(4), _title.Y, _title.Width - R(4), _title.Height), Fx.LeftEllipsis);
        if (_hover == 0) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _prev, R(4));
        if (_hover == 1) Fx.FillRound(g, Color.FromArgb(22, 255, 255, 255), _next, R(4));
        Txt.Draw(g, "", GlyphFont, white, _prev, Fx.Center); // nach oben = vorheriger Monat
        Txt.Draw(g, "", GlyphFont, white, _next, Fx.Center);

        int cell = _grid.Width / 7;
        var first = culture.DateTimeFormat.FirstDayOfWeek;
        for (int c = 0; c < 7; c++)
        {
            var day = (DayOfWeek)(((int)first + c) % 7);
            var name = culture.DateTimeFormat.GetShortestDayName(day);
            Txt.Draw(g, name, TextFont, white, new Rectangle(_grid.X + c * cell, _grid.Y, cell, cell), Fx.Center);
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
                Txt.Draw(g, d.Day.ToString(culture), TextFont, dark, r, Fx.Center);
            }
            else
                Txt.Draw(g, d.Day.ToString(culture), TextFont, inMonth ? white : gray, r, Fx.Center);
        }

        Fx.FillRound(g, Color.FromArgb(_hover == 3 ? 34 : 20, 255, 255, 255), _notify, R(4));
        Txt.Draw(g, "", GlyphFont, white, new Rectangle(_notify.X + R(8), _notify.Y, R(18), _notify.Height), Fx.Center);
        Txt.Draw(g, L.T("Windows-Mitteilungscenter", "Windows notification center"), TextFont, white,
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
                _ = Notes.ClearAsync(_notes.Select(n => n.Id).ToList());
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

/// <summary>Verbundene Netzlaufwerke – Klick öffnet das Laufwerk im Explorer.</summary>
internal sealed class DrivesFlyout : BarFlyout
{
    private List<Net.Drive> _drives = new();
    private readonly List<Rectangle> _rows = new();
    private Rectangle _manage;
    private int _hover = -1;

    public void ShowAt(Rectangle anchor, int barTop, Rectangle clamp, float s)
    {
        ScaleFonts(s);
        _drives = Net.MappedDrives();
        int w = R(320), pad = R(12), y = pad + R(30);
        _rows.Clear();
        foreach (var _ in _drives)
        {
            _rows.Add(new Rectangle(pad, y, w - 2 * pad, R(40)));
            y += R(42);
        }
        if (_drives.Count == 0) y += R(40);
        y += R(6);
        _manage = new Rectangle(pad, y, w - 2 * pad, R(34));
        y += R(34) + pad;
        ShowAbove(anchor, barTop, clamp, new Size(w, y));
    }

    protected override void PaintContent(Graphics g)
    {
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(165, 165, 170));
        int pad = R(12);
        Txt.Draw(g, L.T("Netzlaufwerke", "Network drives"), Big, white, new RectangleF(pad + R(4), pad - R(2), Width - 2 * pad, R(26)), Fx.LeftEllipsis);
        if (_drives.Count == 0)
            Txt.Draw(g, L.T("Keine Netzlaufwerke verbunden", "No network drives connected"), TextFont, gray,
                new RectangleF(pad, pad + R(30), Width - 2 * pad, R(40)), Fx.Center);
        for (int i = 0; i < _rows.Count && i < _drives.Count; i++)
        {
            var r = _rows[i];
            var d = _drives[i];
            Fx.FillRound(g, Color.FromArgb(_hover == i ? 32 : 16, 255, 255, 255), r, R(6));
            Txt.Draw(g, "\uE8CE", Glyph16, white, new Rectangle(r.X + R(6), r.Y, R(30), r.Height), Fx.Center);
            Txt.Draw(g, $"{d.Name}  ({d.Letter}:)", TextFont, white, new RectangleF(r.X + R(44), r.Y + R(3), r.Width - R(52), R(18)), Fx.LeftEllipsis);
            Txt.Draw(g, d.Remote, TextFont, gray, new RectangleF(r.X + R(44), r.Y + R(20), r.Width - R(52), R(18)), Fx.LeftEllipsis);
        }
        Fx.FillRound(g, Color.FromArgb(_hover == 100 ? 34 : 20, 255, 255, 255), _manage, R(4));
        Txt.Draw(g, "\uEC27", GlyphFont, white, new Rectangle(_manage.X + R(8), _manage.Y, R(18), _manage.Height), Fx.Center);
        Txt.Draw(g, L.T("Dieser PC öffnen", "Open This PC"), TextFont, white,
            new RectangleF(_manage.X + R(32), _manage.Y, _manage.Width - R(36), _manage.Height), Fx.LeftEllipsis);
    }

    private int HitIndex(Point p)
    {
        for (int i = 0; i < _rows.Count; i++) if (_rows[i].Contains(p)) return i;
        return _manage.Contains(p) ? 100 : -1;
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
        if (e.Button != MouseButtons.Left) return;
        int i = HitIndex(e.Location);
        if (i == 100) { CloseFlyout(); Open("shell:MyComputerFolder"); }
        else if (i >= 0 && i < _drives.Count) { CloseFlyout(); Open(_drives[i].Letter + ":\\"); }
    }
}
