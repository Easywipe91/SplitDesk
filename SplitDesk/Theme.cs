using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Dunkles Design für Einstellungen &amp; Co. – folgt dem App-Modus von Windows (Einstellungen → Personalisierung → Farben).</summary>
internal static class Theme
{
    public static readonly Color Bg = Color.FromArgb(32, 32, 32);
    public static readonly Color Panel = Color.FromArgb(43, 43, 43);
    public static readonly Color CtrlBg = Color.FromArgb(45, 45, 45);
    public static readonly Color Hover = Color.FromArgb(58, 58, 58);
    public static readonly Color Border = Color.FromArgb(70, 70, 70);
    public static readonly Color TextColor = Color.FromArgb(240, 240, 240);
    public static readonly Color GrayColor = Color.FromArgb(160, 160, 160);

    public static bool Dark
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }
    }

    private static readonly List<NativeWindow> Hiders = new();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);

    /// <summary>Am Ende des Konstruktors aufrufen.</summary>
    public static void Apply(Form form)
    {
        if (!Dark) return;
        OnHandle(form, h =>
        {
            int on = 1;
            DwmSetWindowAttribute(h, 20, ref on, 4); // dunkle Titelleiste (DWMWA_USE_IMMERSIVE_DARK_MODE)
        });
        form.BackColor = Bg;
        form.ForeColor = TextColor;
        foreach (Control c in form.Controls.Cast<Control>().ToList()) Style(c);
    }

    private static void OnHandle(Control c, Action<IntPtr> action)
    {
        if (c.IsHandleCreated) action(c.Handle);
        else c.HandleCreated += (_, _) => action(c.Handle);
    }

    private static void Style(Control c)
    {
        switch (c)
        {
            case TabControl tabs:
                DarkTabs(tabs);
                break;
            case TabPage page:
                page.UseVisualStyleBackColor = false;
                page.BackColor = Bg;
                page.ForeColor = TextColor;
                break;
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                b.BackColor = CtrlBg;
                b.ForeColor = TextColor;
                b.FlatAppearance.BorderColor = Border;
                b.FlatAppearance.MouseOverBackColor = Hover;
                b.FlatAppearance.MouseDownBackColor = Border;
                b.UseVisualStyleBackColor = false;
                break;
            case CheckBox cb:
                cb.ForeColor = TextColor;
                cb.BackColor = Color.Transparent;
                break;
            case ComboBox combo:
                combo.FlatStyle = FlatStyle.Flat;
                combo.BackColor = CtrlBg;
                combo.ForeColor = TextColor;
                OnHandle(combo, h => SetWindowTheme(h, "DarkMode_CFD", null));
                break;
            case NumericUpDown num:
                num.BackColor = CtrlBg;
                num.ForeColor = TextColor;
                num.BorderStyle = BorderStyle.FixedSingle;
                break;
            case TextBox tb:
                tb.BackColor = Panel;
                tb.ForeColor = TextColor;
                tb.BorderStyle = BorderStyle.FixedSingle;
                OnHandle(tb, h => SetWindowTheme(h, "DarkMode_Explorer", null));
                break;
            case TrackBar tr:
                tr.BackColor = Bg;
                break;
            case ListView lv:
                DarkList(lv);
                break;
            case Label l:
                l.ForeColor = l.ForeColor.ToArgb() == SystemColors.GrayText.ToArgb() ? GrayColor
                            : l.ForeColor.ToArgb() == SystemColors.ControlText.ToArgb() ? TextColor
                            : l.ForeColor;
                break;
        }
        foreach (Control child in c.Controls.Cast<Control>().ToList()) Style(child);
    }

    private static void DarkList(ListView lv)
    {
        lv.BackColor = Panel;
        lv.ForeColor = TextColor;
        lv.BorderStyle = BorderStyle.FixedSingle;
        OnHandle(lv, h => SetWindowTheme(h, "DarkMode_Explorer", null)); // dunkle Bildlaufleiste
        if (lv.View != View.Details) return;
        lv.OwnerDraw = true;
        lv.DrawColumnHeader += (_, e) =>
        {
            using (var bg = new SolidBrush(CtrlBg)) e.Graphics.FillRectangle(bg, e.Bounds);
            using (var line = new Pen(Border))
            {
                e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 5);
            }
            var r = Rectangle.Inflate(e.Bounds, -6, 0);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text, lv.Font, r, TextColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        };
        lv.DrawItem += (_, e) => e.DrawDefault = true;
        lv.DrawSubItem += (_, e) => e.DrawDefault = true;
    }

    /// <summary>Reiter: Windows zeichnet die Reiterleiste immer hell – deshalb eigene, dunkle Reiterleiste darüber.</summary>
    private static void DarkTabs(TabControl tabs)
    {
        var parent = tabs.Parent;
        if (parent == null) return;
        const int headerH = 32;
        var hider = new TabHeaderHider();
        hider.AssignHandle(tabs.Handle);
        Hiders.Add(hider);

        var header = new TabHeader(tabs) { Bounds = new Rectangle(tabs.Left, tabs.Top, tabs.Width, headerH) };
        tabs.SetBounds(tabs.Left, tabs.Top + headerH + 2, tabs.Width, tabs.Height - headerH - 2);
        parent.Controls.Add(header);
        foreach (TabPage p in tabs.TabPages) Style(p);
    }

    /// <summary>Blendet die Reiterleiste des TabControls aus (TCM_ADJUSTRECT), die Seiten füllen den ganzen Bereich.</summary>
    private sealed class TabHeaderHider : NativeWindow
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x1328) { m.Result = (IntPtr)1; return; }
            base.WndProc(ref m);
        }
    }

    private sealed class TabHeader : System.Windows.Forms.Control
    {
        private readonly TabControl _tabs;
        private int _hover = -1;
        private readonly List<Rectangle> _rects = new();

        public TabHeader(TabControl tabs)
        {
            _tabs = tabs;
            DoubleBuffered = true;
            BackColor = Bg;
            Font = tabs.Font;
            Cursor = Cursors.Hand;
            tabs.SelectedIndexChanged += (_, _) => Invalidate();
        }

        private void Measure(Graphics g)
        {
            _rects.Clear();
            int x = 0;
            foreach (TabPage p in _tabs.TabPages)
            {
                int w = TextRenderer.MeasureText(g, p.Text, Font).Width + 18;
                _rects.Add(new Rectangle(x, 0, w, Height));
                x += w + 2;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Measure(g);
            var accent = Fx.AccentLight();
            for (int i = 0; i < _rects.Count; i++)
            {
                var r = _rects[i];
                bool sel = i == _tabs.SelectedIndex;
                if (sel || i == _hover)
                {
                    using var b = new SolidBrush(sel ? CtrlBg : Color.FromArgb(38, 38, 38));
                    g.FillRectangle(b, r);
                }
                TextRenderer.DrawText(g, _tabs.TabPages[i].Text, Font, r, sel ? TextColor : GrayColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                if (sel)
                {
                    using var a = new SolidBrush(accent);
                    g.FillRectangle(a, r.X + r.Width / 2 - 8, r.Bottom - 3, 16, 3);
                }
            }
            using var line = new Pen(Border);
            g.DrawLine(line, 0, Height - 1, Width, Height - 1);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = _rects.FindIndex(r => r.Contains(e.Location));
            if (h != _hover) { _hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int i = _rects.FindIndex(r => r.Contains(e.Location));
            if (i >= 0) _tabs.SelectedIndex = i;
        }
    }
}
