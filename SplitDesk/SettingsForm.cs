namespace SplitDesk;

/// <summary>Einfaches Einstellungsfenster. Änderungen werden sofort übernommen.</summary>
internal sealed class SettingsForm : Form
{
    private readonly Func<AppConfig> _cfg;
    private readonly Func<IEnumerable<string>> _runningExes;
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 300 };
    private bool _loading;

    private readonly TrackBar _split = new();
    private readonly Label _splitValue = new();
    private readonly CheckBox _maximize = new();
    private readonly CheckBox _halfFull = new();
    private readonly CheckBox _ownBar = new();
    private readonly Label _barSideLabel = new();
    private readonly ComboBox _barSide = new();
    private readonly Label _barHeightLabel = new();
    private readonly NumericUpDown _barHeight = new();
    private readonly Label _barHeightUnit = new();
    private readonly Label _transpLabel = new();
    private readonly TrackBar _transp = new();
    private readonly Label _transpValue = new();
    private readonly CheckBox _blur = new();
    private readonly ComboBox _gameSide = new();
    private readonly CheckBox _clip = new();
    private readonly ListBox _games = new();
    private readonly Button _addFile = new();
    private readonly Button _addRunning = new();
    private readonly Button _remove = new();
    private readonly CheckBox _autostart = new();
    private readonly CheckBox _autoUpdate = new();
    private readonly Button _checkUpdate = new();
    private readonly Label _updateStatus = new();
    private readonly Label _status = new();

    public bool AllowClose { get; set; }

    /// <summary>Konfiguration wurde geändert und soll angewendet werden.</summary>
    public event Action? SettingsChanged;

    /// <summary>"Jetzt prüfen" wurde geklickt.</summary>
    public event Action? UpdateCheckRequested;

    public SettingsForm(Func<AppConfig> cfg, Func<IEnumerable<string>> runningExes)
    {
        _cfg = cfg;
        _runningExes = runningExes;

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "SplitDesk – Monitor-Aufteilung";
        Icon = AppIcon.Get();
        Font = new Font("Segoe UI", 9f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(480, 836);

        // ---- Aufteilung & Fenster ----
        var g1 = Group("Aufteilung && Fenster", 10, 126);
        Lbl(g1, "Linke Hälfte:", 12, 30);
        _split.Minimum = 30;
        _split.Maximum = 70;
        _split.TickStyle = TickStyle.None;
        _split.SmallChange = 1;
        _split.LargeChange = 5;
        _split.AutoSize = false;
        Place(g1, _split, 100, 24, 250, 30);
        _splitValue.AutoSize = true;
        Place(g1, _splitValue, 360, 30);
        _maximize.Text = "Maximieren füllt nur die eigene Hälfte";
        _maximize.AutoSize = true;
        Place(g1, _maximize, 12, 66);
        _halfFull.Text = "Vollbild (z. B. YouTube) nur auf der eigenen Hälfte";
        _halfFull.AutoSize = true;
        Place(g1, _halfFull, 12, 92);

        // ---- Taskleiste ----
        var g2 = Group("Taskleiste", 144, 150);
        _ownBar.Text = "Eigene Taskleiste im Windows-11-Stil (Windows-Taskleiste ausblenden)";
        _ownBar.AutoSize = true;
        Place(g2, _ownBar, 12, 24);
        _barSideLabel.Text = "Seite:";
        _barSideLabel.AutoSize = true;
        Place(g2, _barSideLabel, 30, 57);
        _barSide.DropDownStyle = ComboBoxStyle.DropDownList;
        _barSide.Items.AddRange(new object[] { "Beide Hälften", "Links", "Rechts" });
        Place(g2, _barSide, 80, 53, 125);
        _barHeightLabel.Text = "Höhe:";
        _barHeightLabel.AutoSize = true;
        Place(g2, _barHeightLabel, 220, 57);
        _barHeight.Minimum = 32;
        _barHeight.Maximum = 96;
        Place(g2, _barHeight, 265, 53, 60);
        _barHeightUnit.Text = "px";
        _barHeightUnit.AutoSize = true;
        Place(g2, _barHeightUnit, 330, 57);
        _transpLabel.Text = "Transparenz:";
        _transpLabel.AutoSize = true;
        Place(g2, _transpLabel, 30, 92);
        _transp.Minimum = 0;
        _transp.Maximum = 100;
        _transp.TickStyle = TickStyle.None;
        _transp.SmallChange = 5;
        _transp.LargeChange = 10;
        _transp.AutoSize = false;
        Place(g2, _transp, 110, 86, 230, 30);
        _transpValue.AutoSize = true;
        Place(g2, _transpValue, 350, 92);
        _blur.Text = "Hintergrund unscharf (Acrylic)";
        _blur.AutoSize = true;
        Place(g2, _blur, 30, 120);

        // ---- Spiele ----
        var g3 = Group("Spiele", 302, 238);
        Lbl(g3, "Spiele laufen auf der:", 12, 28);
        _gameSide.DropDownStyle = ComboBoxStyle.DropDownList;
        _gameSide.Items.AddRange(new object[] { "linken Hälfte", "rechten Hälfte" });
        Place(g3, _gameSide, 150, 24, 140);
        _clip.Text = "Maus im Spiel festhalten";
        _clip.AutoSize = true;
        Place(g3, _clip, 12, 56);
        Lbl(g3, "Gespeicherte Spiele:", 12, 84);
        _games.IntegralHeight = false;
        Place(g3, _games, 12, 104, 300, 94);
        _addFile.Text = "Hinzufügen …";
        Place(g3, _addFile, 322, 104, 120, 27);
        _addRunning.Text = "Laufendes Programm ▾";
        Place(g3, _addRunning, 322, 137, 120, 27);
        _remove.Text = "Entfernen";
        Place(g3, _remove, 322, 170, 120, 27);
        var hint = new Label
        {
            Text = "Tipp: Im Spiel „Randlos“ oder „Fenster“ wählen und Strg+Alt+G drücken – " +
                   "dann wird es hier gespeichert.",
            ForeColor = SystemColors.GrayText,
            AutoSize = false,
        };
        Place(g3, hint, 12, 204, 430, 30);

        // ---- Tastenkürzel ----
        var g4 = Group("Tastenkürzel", 548, 168);
        var keys = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            MultiSelect = false,
            TabStop = false,
        };
        keys.Columns.Add("Kürzel", 120);
        keys.Columns.Add("Aktion", 290);
        foreach (var (k, a) in new[]
                 {
                     ("Strg+Alt+←", "Aktives Fenster auf die linke Hälfte"),
                     ("Strg+Alt+→", "Aktives Fenster auf die rechte Hälfte"),
                     ("Strg+Alt+↑", "Auf Hälfte maximieren / zurück"),
                     ("Strg+Alt+↓", "Ursprüngliche Größe wiederherstellen"),
                     ("Strg+Alt+G", "Aktives Programm als Spiel speichern / entfernen"),
                     ("Strg+Alt+C", "Maus im Spiel festhalten an / aus"),
                 })
            keys.Items.Add(new ListViewItem(new[] { k, a }));
        Place(g4, keys, 12, 22, 430, 136);

        // ---- Unten ----
        _autostart.Text = "Mit Windows starten (im Hintergrund)";
        _autostart.AutoSize = true;
        Place(this, _autostart, 14, 726);
        _status.AutoSize = true;
        _status.Text = "Läuft";
        _autoUpdate.Text = "Automatisch aktualisieren";
        _autoUpdate.AutoSize = true;
        Place(this, _autoUpdate, 14, 752);
        _checkUpdate.Text = "Jetzt nach Updates suchen";
        Place(this, _checkUpdate, 290, 748, 176, 27);
        _updateStatus.AutoSize = true;
        _updateStatus.ForeColor = SystemColors.GrayText;
        _updateStatus.Text = $"Version {Updater.Current.ToString(3)}";
        Place(this, _updateStatus, 14, 780);
        Place(this, _status, 14, 806);

        ResumeLayout(false);
        PerformLayout();

        WireEvents();
        LoadFromConfig();
    }

    // ---------------- Aufbau-Helfer ----------------

    private GroupBox Group(string text, int y, int h)
    {
        var g = new GroupBox { Text = text, Location = new Point(12, y), Size = new Size(456, h) };
        Controls.Add(g);
        return g;
    }

    private static void Lbl(Control parent, string text, int x, int y) =>
        Place(parent, new Label { Text = text, AutoSize = true }, x, y);

    private static void Place(Control parent, Control c, int x, int y, int w = 0, int h = 0)
    {
        c.Location = new Point(x, y);
        if (w > 0) c.Width = w;
        if (h > 0) c.Height = h;
        parent.Controls.Add(c);
    }

    // ---------------- Logik ----------------

    private void WireEvents()
    {
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Changed();
        };

        _split.ValueChanged += (_, _) =>
        {
            UpdateSplitLabel();
            if (_loading) return;
            _cfg().SplitRatio = _split.Value / 100.0;
            Debounce();
        };
        _halfFull.CheckedChanged += (_, _) => { if (!_loading) { _cfg().HalfFullscreen = _halfFull.Checked; Changed(); } };
        _maximize.CheckedChanged += (_, _) => { if (!_loading) { _cfg().InterceptMaximize = _maximize.Checked; Changed(); } };
        _ownBar.CheckedChanged += (_, _) =>
        {
            UpdateEnabled();
            if (!_loading) { _cfg().HideWindowsTaskbar = _ownBar.Checked; Changed(); }
        };
        _barSide.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading) { _cfg().TaskbarSide = _barSide.SelectedIndex switch { 1 => "Left", 2 => "Right", _ => "Both" }; Changed(); }
        };
        _barHeight.ValueChanged += (_, _) =>
        {
            if (!_loading) { _cfg().TaskbarHeight = (int)_barHeight.Value; Debounce(); }
        };
        _transp.ValueChanged += (_, _) =>
        {
            _transpValue.Text = $"{_transp.Value} %";
            if (!_loading) { _cfg().TaskbarTransparency = _transp.Value; Debounce(); }
        };
        _blur.CheckedChanged += (_, _) => { if (!_loading) { _cfg().TaskbarBlur = _blur.Checked; Changed(); } };
        _gameSide.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading) { _cfg().GameSide = _gameSide.SelectedIndex == 1 ? "Right" : "Left"; Changed(); }
        };
        _clip.CheckedChanged += (_, _) => { if (!_loading) { _cfg().ClipCursorInGames = _clip.Checked; Changed(); } };

        _addFile.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog
            {
                Title = "Spiel auswählen",
                Filter = "Programme (*.exe)|*.exe",
            };
            if (dlg.ShowDialog(this) == DialogResult.OK) AddGame(Path.GetFileName(dlg.FileName));
        };

        _addRunning.Click += (_, _) =>
        {
            var menu = new ContextMenuStrip();
            var cfg = _cfg();
            foreach (var exe in _runningExes().Where(e => !cfg.IsGame(e)).OrderBy(e => e))
            {
                var name = exe;
                menu.Items.Add(name, null, (_, _) => AddGame(name));
            }
            if (menu.Items.Count == 0) menu.Items.Add(new ToolStripMenuItem("Keine weiteren Programme offen") { Enabled = false });
            menu.Show(_addRunning, new Point(0, _addRunning.Height));
        };

        _remove.Click += (_, _) => RemoveSelected();
        _games.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) RemoveSelected(); };
        _games.SelectedIndexChanged += (_, _) => _remove.Enabled = _games.SelectedIndex >= 0;

        _autostart.CheckedChanged += (_, _) => { if (!_loading) Autostart.Set(_autostart.Checked); };
        _autoUpdate.CheckedChanged += (_, _) => { if (!_loading) { _cfg().AutoUpdate = _autoUpdate.Checked; Changed(); } };
        _checkUpdate.Click += (_, _) => UpdateCheckRequested?.Invoke();
    }

    private void Changed()
    {
        if (_loading) return;
        SettingsChanged?.Invoke();
    }

    private void Debounce()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private void AddGame(string exe)
    {
        var cfg = _cfg();
        exe = AppConfig.Normalize(exe);
        if (!cfg.IsGame(exe)) cfg.Games.Add(exe);
        ReloadGames();
        Changed();
    }

    private void RemoveSelected()
    {
        if (_games.SelectedItem is not string exe) return;
        _cfg().Games.RemoveAll(g => AppConfig.Normalize(g) == exe);
        ReloadGames();
        Changed();
    }

    private void UpdateSplitLabel() =>
        _splitValue.Text = $"{_split.Value} % | {100 - _split.Value} %";

    private void UpdateEnabled()
    {
        bool own = _ownBar.Checked;
        _barSide.Enabled = _barHeight.Enabled = own;
        _barSideLabel.Enabled = _barHeightLabel.Enabled = _barHeightUnit.Enabled = own;
        _transp.Enabled = _transpLabel.Enabled = _transpValue.Enabled = _blur.Enabled = own;
    }

    /// <summary>Alle Felder aus der aktuellen Konfiguration füllen.</summary>
    public void LoadFromConfig()
    {
        _loading = true;
        try
        {
            var cfg = _cfg();
            _split.Value = Math.Clamp((int)Math.Round(cfg.SplitRatio * 100), _split.Minimum, _split.Maximum);
            UpdateSplitLabel();
            _maximize.Checked = cfg.InterceptMaximize;
            _halfFull.Checked = cfg.HalfFullscreen;
            _ownBar.Checked = cfg.HideWindowsTaskbar;
            _barSide.SelectedIndex = cfg.BarOnLeft && cfg.BarOnRight ? 0 : cfg.BarOnLeft ? 1 : 2;
            _barHeight.Value = Math.Clamp(cfg.TaskbarHeight, (int)_barHeight.Minimum, (int)_barHeight.Maximum);
            _transp.Value = Math.Clamp(cfg.TaskbarTransparency, 0, 100);
            _transpValue.Text = $"{_transp.Value} %";
            _blur.Checked = cfg.TaskbarBlur;
            _gameSide.SelectedIndex = cfg.GamesOnLeft ? 0 : 1;
            _clip.Checked = cfg.ClipCursorInGames;
            _autostart.Checked = Autostart.IsEnabled;
            _autoUpdate.Checked = cfg.AutoUpdate;
            ReloadGames();
            UpdateEnabled();
        }
        finally
        {
            _loading = false;
        }
    }

    public void ReloadGames()
    {
        var selected = _games.SelectedItem as string;
        _games.BeginUpdate();
        _games.Items.Clear();
        foreach (var g in _cfg().Games.Select(AppConfig.Normalize).Distinct().OrderBy(g => g))
            _games.Items.Add(g);
        _games.EndUpdate();
        if (selected != null && _games.Items.Contains(selected)) _games.SelectedItem = selected;
        _remove.Enabled = _games.SelectedIndex >= 0;
    }

    public void SetUpdateStatus(string text, bool busy = false)
    {
        _updateStatus.Text = text;
        _checkUpdate.Enabled = !busy;
    }

    public void SetStatus(string text)
    {
        if (_status.Text != text) _status.Text = text;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Schließen = in den Tray minimieren
        if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }
}
