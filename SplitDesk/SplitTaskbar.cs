namespace SplitDesk;

/// <summary>Schlanke eigene Taskleiste, die nur eine Hälfte belegt.</summary>
internal sealed class SplitTaskbar : Form
{
    private static readonly Color BackCol = Color.FromArgb(28, 28, 30);
    private static readonly Color ButtonCol = Color.FromArgb(28, 28, 30);
    private static readonly Color HoverCol = Color.FromArgb(55, 55, 60);
    private static readonly Color ActiveCol = Color.FromArgb(62, 62, 70);
    private static readonly Color AccentCol = Color.FromArgb(76, 160, 255);

    private readonly TableLayoutPanel _table;
    private readonly FlowLayoutPanel _windows;
    private readonly Button _start;
    private readonly Button _tray;
    private readonly Label _clock;
    private readonly ContextMenuStrip _winMenu;
    private readonly Dictionary<IntPtr, Button> _buttons = new();
    private readonly Dictionary<IntPtr, Image?> _icons = new();
    private readonly List<IntPtr> _order = new();
    private readonly uint _taskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated");
    private IntPtr _lastForeground;
    private IntPtr _menuTarget;

    public bool AllowClose { get; set; }

    public event Action<int>? HotkeyPressed;
    public event Action? TrayToggleRequested;
    public event Action? ExplorerRestarted;
    public event Action<IntPtr, bool>? DockRequested;

    public SplitTaskbar()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = BackCol;
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9f);
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;

        _start = MakeButton("⊞", 16f); // ⊞
        _start.Click += (_, _) => Win.Tap(Native.VK_LWIN);

        _tray = MakeButton("˄", 12f); // ˄
        _tray.Click += (_, _) => TrayToggleRequested?.Invoke();

        _clock = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.White,
            Margin = Padding.Empty,
        };
        _clock.Click += (_, _) => Win.Tap(Native.VK_LWIN, Native.VK_N); // Kalender/Benachrichtigungen

        _windows = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            AutoScroll = false,
            Margin = Padding.Empty,
            Padding = new Padding(2, 0, 2, 0),
            BackColor = BackCol,
        };

        _table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = BackCol,
        };
        _table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 32));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        _table.Controls.Add(_start, 0, 0);
        _table.Controls.Add(_windows, 1, 0);
        _table.Controls.Add(_tray, 2, 0);
        _table.Controls.Add(_clock, 3, 0);
        Controls.Add(_table);

        _winMenu = new ContextMenuStrip();
        _winMenu.Items.Add("Links andocken", null, (_, _) => DockRequested?.Invoke(_menuTarget, true));
        _winMenu.Items.Add("Rechts andocken", null, (_, _) => DockRequested?.Invoke(_menuTarget, false));
        _winMenu.Items.Add(new ToolStripSeparator());
        _winMenu.Items.Add("Schließen", null, (_, _) =>
            Native.PostMessage(_menuTarget, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero));

        UpdateClock();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST); // nicht in Alt+Tab
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    private Button MakeButton(string text, float size)
    {
        var b = new Button
        {
            Text = text,
            Dock = DockStyle.Fill,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Symbol", size),
            ForeColor = Color.White,
            BackColor = ButtonCol,
            Margin = Padding.Empty,
            TabStop = false,
            UseMnemonic = false,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = HoverCol;
        return b;
    }

    /// <summary>Position/Größe setzen und Spalten passend zur Höhe skalieren.</summary>
    public void ApplyBounds(Rectangle bounds)
    {
        Bounds = bounds;
        int h = bounds.Height;
        _table.ColumnStyles[0].Width = h;
        _table.ColumnStyles[2].Width = (int)(h * 0.65);
        _table.ColumnStyles[3].Width = (int)(h * 2.0);
        float fontPx = Math.Max(9f, h / 4.2f);
        _clock.Font = new Font("Segoe UI", fontPx, GraphicsUnit.Pixel);
        foreach (var b in _buttons.Values) SizeWindowButton(b);
        LayoutWindowButtons();
    }

    public void SetLastForeground(IntPtr h)
    {
        if (h == IntPtr.Zero || Win.IsOwnProcess(h)) return;
        _lastForeground = Native.GetAncestor(h, Native.GA_ROOT);
        HighlightActive();
    }

    /// <summary>Im Spiel: hinter das Spiel legen. Sonst: immer im Vordergrund.</summary>
    public void SetGameMode(bool gameForeground, IntPtr game)
    {
        if (!IsHandleCreated) return;
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        if (gameForeground)
        {
            Native.SetWindowPos(Handle, Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            if (game != IntPtr.Zero) Native.SetWindowPos(Handle, game, 0, 0, 0, 0, flags); // direkt hinter das Spiel
        }
        else
        {
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        }
    }

    public void UpdateClock()
    {
        var now = DateTime.Now;
        _clock.Text = $"{now:HH:mm}\n{now:dd.MM.yyyy}";
    }

    // ---------------- Fensterliste ----------------

    public void RefreshWindows()
    {
        var current = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (Win.IsAppWindow(h)) current.Add(h);
            return true;
        }, IntPtr.Zero);

        var currentSet = current.ToHashSet();
        _order.RemoveAll(h => !currentSet.Contains(h));
        // EnumWindows liefert Z-Reihenfolge; neue Fenster hinten anhängen, damit die Leiste ruhig bleibt
        foreach (var h in Enumerable.Reverse(current))
            if (!_order.Contains(h)) _order.Add(h);

        _windows.SuspendLayout();

        foreach (var dead in _buttons.Keys.Where(k => !currentSet.Contains(k)).ToList())
        {
            var b = _buttons[dead];
            _windows.Controls.Remove(b);
            b.Dispose();
            _buttons.Remove(dead);
            if (_icons.TryGetValue(dead, out var img)) img?.Dispose();
            _icons.Remove(dead);
        }

        for (int i = 0; i < _order.Count; i++)
        {
            var h = _order[i];
            if (!_buttons.TryGetValue(h, out var b))
            {
                b = CreateWindowButton(h);
                _buttons[h] = b;
                _windows.Controls.Add(b);
            }
            var title = Win.Title(h);
            if (b.Text != title) b.Text = title;
            _windows.Controls.SetChildIndex(b, i);
        }

        LayoutWindowButtons();
        _windows.ResumeLayout();
        HighlightActive();
    }

    private Button CreateWindowButton(IntPtr h)
    {
        var b = new Button
        {
            Tag = h,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.White,
            BackColor = ButtonCol,
            TextAlign = ContentAlignment.MiddleLeft,
            ImageAlign = ContentAlignment.MiddleLeft,
            TextImageRelation = TextImageRelation.ImageBeforeText,
            AutoEllipsis = true,
            TabStop = false,
            UseMnemonic = false,
            Margin = new Padding(1, 3, 1, 3),
            Padding = new Padding(4, 0, 2, 0),
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = HoverCol;
        b.Paint += PaintIndicator;
        SizeWindowButton(b);

        if (!_icons.TryGetValue(h, out var icon))
        {
            icon = LoadIcon(h, Math.Max(16, (int)(Height * 0.42)));
            _icons[h] = icon;
        }
        b.Image = icon;

        b.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OnWindowClick(h);
            else if (e.Button == MouseButtons.Middle) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            else if (e.Button == MouseButtons.Right)
            {
                _menuTarget = h;
                _winMenu.Show(b, e.Location);
            }
        };
        return b;
    }

    private void SizeWindowButton(Button b) => b.Height = Math.Max(20, Height - 6);

    private void LayoutWindowButtons()
    {
        if (_buttons.Count == 0) return;
        int avail = _windows.ClientSize.Width - _windows.Padding.Horizontal;
        int max = (int)(Height * 4.5);
        int min = Height;
        int w = Math.Clamp(avail / _buttons.Count - 2, min, max);
        foreach (var b in _buttons.Values)
            if (b.Width != w) b.Width = w;
    }

    private void PaintIndicator(object? sender, PaintEventArgs e)
    {
        if (sender is not Button b || b.Tag is not IntPtr h) return;
        bool active = h == _lastForeground && !Native.IsIconic(h);
        using var brush = new SolidBrush(active ? AccentCol : Color.FromArgb(110, 110, 120));
        int barW = active ? b.Width / 3 : b.Width / 6;
        e.Graphics.FillRectangle(brush, (b.Width - barW) / 2, b.Height - 3, barW, 3);
    }

    private void HighlightActive()
    {
        foreach (var (h, b) in _buttons)
        {
            var col = h == _lastForeground && !Native.IsIconic(h) ? ActiveCol : ButtonCol;
            if (b.BackColor != col) b.BackColor = col;
            b.Invalidate();
        }
    }

    private void OnWindowClick(IntPtr h)
    {
        if (h == _lastForeground && !Native.IsIconic(h))
        {
            Native.ShowWindow(h, Native.SW_MINIMIZE);
            _lastForeground = IntPtr.Zero;
        }
        else
        {
            Win.Activate(h);
            _lastForeground = h;
        }
        HighlightActive();
    }

    private static Image? LoadIcon(IntPtr h, int size)
    {
        try
        {
            IntPtr hIcon = IntPtr.Zero;
            foreach (int type in new[] { Native.ICON_SMALL2, Native.ICON_SMALL, Native.ICON_BIG })
            {
                Native.SendMessageTimeout(h, Native.WM_GETICON, new IntPtr(type), IntPtr.Zero,
                    Native.SMTO_ABORTIFHUNG, 50, out hIcon);
                if (hIcon != IntPtr.Zero) break;
            }
            if (hIcon == IntPtr.Zero) hIcon = Native.GetClassLongPtr(h, Native.GCLP_HICONSM);
            if (hIcon == IntPtr.Zero) hIcon = Native.GetClassLongPtr(h, Native.GCLP_HICON);

            if (hIcon != IntPtr.Zero)
            {
                using var ico = Icon.FromHandle(hIcon);
                using var bmp = ico.ToBitmap();
                return new Bitmap(bmp, size, size);
            }

            var path = Win.ProcessPath(Win.Pid(h));
            if (path != null)
            {
                using var ico = Icon.ExtractAssociatedIcon(path);
                if (ico != null)
                {
                    using var bmp = ico.ToBitmap();
                    return new Bitmap(bmp, size, size);
                }
            }
        }
        catch { /* kein Icon */ }
        return null;
    }

    // ---------------- Nachrichten ----------------

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY)
        {
            HotkeyPressed?.Invoke(m.WParam.ToInt32());
            return;
        }
        if (_taskbarCreatedMsg != 0 && m.Msg == (int)_taskbarCreatedMsg)
        {
            ExplorerRestarted?.Invoke();
        }
        base.WndProc(ref m);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutWindowButtons();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!AllowClose && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; // kein Alt+F4
        base.OnFormClosing(e);
    }
}
