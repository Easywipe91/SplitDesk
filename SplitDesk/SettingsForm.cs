namespace SplitDesk;

/// <summary>Einstellungsfenster mit Registerkarten. Änderungen werden sofort übernommen.</summary>
internal sealed class SettingsForm : Form
{
    private readonly Func<AppConfig> _cfg;
    private readonly Func<IEnumerable<string>> _runningExes;
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 300 };
    private bool _loading;

    // Allgemein
    private readonly TrackBar _split = new();
    private readonly Label _splitValue = new();
    private readonly CheckBox _maximize = new();
    private readonly CheckBox _halfFull = new();
    private readonly CheckBox _blackout = new();
    private readonly CheckBox _overBar = new();
    private readonly CheckBox _winArrows = new();
    private readonly CheckBox _dragDock = new();
    private readonly CheckBox _restoreLayout = new();

    // Taskleiste
    private readonly CheckBox _ownBar = new();
    private readonly CheckBox _ownStart = new();
    private readonly CheckBox _sysStats = new();
    private readonly Label _startIconLabel = new();
    private readonly ComboBox _startShape = new();
    private readonly ComboBox _startColor = new();
    private readonly Panel _startPreview = new();
    private readonly Label _barSideLabel = new();
    private readonly ComboBox _barSide = new();
    private readonly ComboBox _battery = new();
    private readonly NumericUpDown _batteryFont = new() { Minimum = 8, Maximum = 16 };
    private readonly CheckBox _batteryPercent = new();
    private readonly Label _batteryFontLabel = new();
    private readonly Label _batteryFontUnit = new();
    private readonly Label _barHeightLabel = new();
    private readonly NumericUpDown _barHeight = new();
    private readonly Label _barHeightUnit = new();
    private readonly Label _transpLabel = new();
    private readonly TrackBar _transp = new();
    private readonly Label _transpValue = new();
    private readonly CheckBox _blur = new();
    private readonly CheckBox _peek = new();

    // Programme
    private readonly ListView _rules = new();
    private readonly Button _ruleAddFile = new();
    private readonly Button _ruleAddRunning = new();
    private readonly Button _ruleRemove = new();
    private readonly Label _ruleSideLabel = new();
    private readonly ComboBox _ruleSide = new();
    private readonly Label _ruleSlotLabel = new();
    private readonly ComboBox _ruleSlot = new();
    private readonly CheckBox _remember = new();

    // Spiele
    private readonly ComboBox _gameSide = new();
    private readonly CheckBox _clip = new();
    private readonly ListBox _games = new();
    private readonly Button _addFile = new();
    private readonly Button _addRunning = new();
    private readonly Button _remove = new();
    private readonly CheckBox _gameFull = new();

    // Sichern / Laden
    private readonly Button _export = new();
    private readonly Button _import = new();
    private readonly Button _report = new();

    /// <summary>Eintrag in der Spieleliste.</summary>
    private sealed record GameItem(string Exe, bool Full)
    {
        public override string ToString() => Full ? L.T($"{Exe}   (ganzer Monitor)", $"{Exe}   (full monitor)") : Exe;
    }

    // Unten
    private readonly CheckBox _autostart = new();
    private readonly CheckBox _autoUpdate = new();
    private readonly CheckBox _fastStart = new();
    private readonly ToolTip _tip = new();
    private readonly Button _checkUpdate = new();
    private readonly ThinBar _updateBar = new() { Visible = false };
    private readonly Label _updateStatus = new();
    private readonly Label _status = new();

    public bool AllowClose { get; set; }

    /// <summary>Konfiguration wurde geändert und soll angewendet werden.</summary>
    public event Action? SettingsChanged;

    /// <summary>Regel für ein Programm wurde hinzugefügt oder geändert (Exe-Name).</summary>
    public event Action<string>? RuleChanged;

    /// <summary>"Fehlerbericht erstellen" wurde geklickt.</summary>
    public event Action? ReportRequested;

    /// <summary>Gesicherte Einstellungen sollen übernommen werden.</summary>
    public event Action<AppConfig>? ImportRequested;

    public SceneTab Scenes { get; }

    /// <summary>"Jetzt prüfen" wurde geklickt.</summary>
    public event Action? UpdateCheckRequested;

    public SettingsForm(Func<AppConfig> cfg, Func<IEnumerable<string>> runningExes)
    {
        _cfg = cfg;
        _runningExes = runningExes;

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = L.T("SplitDesk – Monitor-Aufteilung", "SplitDesk – Monitor split");
        Icon = AppIcon.Get();
        Font = new Font("Segoe UI", 9f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(540, 554);

        var tabs = new TabControl { Location = new Point(10, 10), Size = new Size(520, 404) };
        Controls.Add(tabs);
        BuildGeneral(Page(tabs, L.T("Allgemein", "General")));
        BuildTaskbar(Page(tabs, L.T("Taskleiste", "Taskbar")));
        BuildStats(Page(tabs, L.T("System", "System")));
        BuildRules(Page(tabs, L.T("Programme", "Programs")));
        Scenes = new SceneTab(Page(tabs, L.T("Szenen", "Scenes")), cfg);
        BuildGames(Page(tabs, L.T("Spiele", "Games")));
        BuildKeys(Page(tabs, L.T("Kürzel", "Shortcuts")));

        // ---- Unten (immer sichtbar) ----
        _autostart.Text = L.T("Mit Windows starten (im Hintergrund)", "Start with Windows (in background)");
        _autostart.AutoSize = true;
        Place(this, _autostart, 14, 426);
        _fastStart.Text = L.T("Schnell und mit Adminrechten starten", "Start fast and with admin rights");
        _fastStart.AutoSize = true;
        Place(this, _fastStart, 32, 450);
        _tip.SetToolTip(_fastStart, L.T(
            "Startet über die Aufgabenplanung direkt bei der Anmeldung (ohne Verzögerung) und kann auch Fenster verwalten, die als Administrator laufen.",
            "Starts via Task Scheduler right at sign-in (no delay) and can also manage windows running as administrator."));
        _autoUpdate.Text = L.T("Automatisch aktualisieren", "Update automatically");
        _autoUpdate.AutoSize = true;
        Place(this, _autoUpdate, 14, 478);
        _checkUpdate.Text = L.T("Jetzt nach Updates suchen", "Check for updates now");
        Place(this, _checkUpdate, 350, 474, 178, 27);
        _updateStatus.AutoSize = true;
        _updateStatus.ForeColor = SystemColors.GrayText;
        _updateStatus.Text = $"Version {Updater.Current.ToString(3)}";
        Place(this, _updateStatus, 14, 506);
        Place(this, _updateBar, 350, 511, 178, 6);
        _status.AutoSize = true;
        _status.Text = L.T("Läuft", "Running");
        Place(this, _status, 14, 530);

        ResumeLayout(false);
        PerformLayout();
        Theme.Apply(this); // dunkles Design, wenn Windows auf „Dunkel“ steht

        WireEvents();
        LoadFromConfig();
    }

    // ---------------- Seiten ----------------

    private void BuildGeneral(Control p)
    {
        Lbl(p, L.T("Linke Hälfte:", "Left half:"), 12, 18);
        _split.Minimum = 30;
        _split.Maximum = 70;
        _split.TickStyle = TickStyle.None;
        _split.SmallChange = 1;
        _split.LargeChange = 5;
        _split.AutoSize = false;
        Place(p, _split, 100, 12, 250, 30);
        _splitValue.AutoSize = true;
        Place(p, _splitValue, 360, 18);

        Check(p, _maximize, L.T("Maximieren füllt nur die eigene Hälfte", "Maximize fills only its own half"), 56);
        Check(p, _halfFull, L.T("Vollbild (z. B. YouTube) nur auf der eigenen Hälfte", "Fullscreen (e.g. YouTube) only on its own half"), 82);
        Check(p, _overBar, L.T("Volle Höhe nutzen (Taskleiste dort verdecken)", "Use the full height (covers the taskbar there)"), 108, 30);
        Check(p, _blackout, L.T("Andere Hälfte dabei schwarz schalten, wenn dort kein Fenster ist", "Turn the other half black meanwhile if no window is there"), 134, 30);
        Check(p, _winArrows, L.T("Win+Pfeiltasten wie bei zwei Monitoren (Hälften + Spalten)", "Win+Arrow keys like two monitors (halves + columns)"), 160);
        Check(p, _dragDock, L.T("Andocken beim Ziehen (ersetzt das Andocken von Windows)", "Snap while dragging (replaces Windows snapping)"), 186);
        Check(p, _restoreLayout, L.T("Fensterpositionen nach Standby / Monitor-Aus wiederherstellen", "Restore window positions after standby / monitor off"), 212);

        Hint(p, L.T("Ziehen: oben = Hälfte oder Spalte wählen · linker/rechter Bildschirmrand = äußere Spalte · ", "Dragging: top = pick half or column · left/right screen edge = outer column · ") +
                L.T("kurz auf der Trennlinie verweilen = innere Spalte.", "pause on the split line = inner column."), 240);

        _export.Text = L.T("Einstellungen sichern …", "Back up settings …");
        Place(p, _export, 12, 280, 170, 27);
        _import.Text = L.T("Einstellungen laden …", "Load settings …");
        Place(p, _import, 190, 280, 170, 27);
        _report.Text = L.T("Fehlerbericht erstellen", "Create error report");
        Place(p, _report, 12, 312, 170, 27);
        Hint(p, L.T("Packt Log, Einstellungen und Systeminfos als ZIP auf den Desktop – zum Weitergeben bei Problemen.", "Puts log, settings and system info as a ZIP on the desktop – to share when something goes wrong."), 342);
    }

    private void BuildTaskbar(Control p)
    {
        Check(p, _ownBar, L.T("Eigene Taskleiste im Windows-11-Stil (Windows-Taskleiste ausblenden)", "Own Windows 11 style taskbar (hide Windows taskbar)"), 14);
        _barSideLabel.Text = L.T("Seite:", "Side:");
        _barSideLabel.AutoSize = true;
        Place(p, _barSideLabel, 30, 47);
        _barSide.DropDownStyle = ComboBoxStyle.DropDownList;
        _barSide.Items.AddRange(new object[] { L.T("Beide Hälften", "Both halves"), L.T("Links", "Left"), L.T("Rechts", "Right") });
        Place(p, _barSide, 80, 43, 125);
        _barHeightLabel.Text = L.T("Höhe:", "Height:");
        _barHeightLabel.AutoSize = true;
        Place(p, _barHeightLabel, 220, 47);
        _barHeight.Minimum = 32;
        _barHeight.Maximum = 96;
        Place(p, _barHeight, 265, 43, 60);
        _barHeightUnit.Text = "px";
        _barHeightUnit.AutoSize = true;
        Place(p, _barHeightUnit, 330, 47);
        _transpLabel.Text = L.T("Transparenz:", "Transparency:");
        _transpLabel.AutoSize = true;
        Place(p, _transpLabel, 30, 82);
        _transp.Minimum = 0;
        _transp.Maximum = 100;
        _transp.TickStyle = TickStyle.None;
        _transp.SmallChange = 5;
        _transp.LargeChange = 10;
        _transp.AutoSize = false;
        Place(p, _transp, 110, 76, 230, 30);
        _transpValue.AutoSize = true;
        Place(p, _transpValue, 350, 82);
        Check(p, _blur, L.T("Hintergrund unscharf (Acrylic)", "Blurred background (acrylic)"), 110, 30);
        Check(p, _ownStart, L.T("Eigenes Startmenü (Start-Knopf und Win-Taste)", "Own start menu (Start button and Win key)"), 136, 30);
        Bind(_ownStart, v => _cfg().OwnStartMenu = v);
        Check(p, _peek, L.T("Fenster groß zeigen, wenn die Maus auf seinem Vorschaubild bleibt", "Show a window at full size while the mouse rests on its preview"), 206, 30);
        Bind(_peek, v => _cfg().PeekPreview = v);

        Lbl(p, L.T("Maus-Akku im Tray:", "Mouse battery in tray:"), 12, 246);
        _battery.DropDownStyle = ComboBoxStyle.DropDownList;
        _battery.Items.AddRange(new object[] { L.T("Aus", "Off"), L.T("Symbol", "Icon"), L.T("Symbol mit Zahl", "Icon with number") });
        Place(p, _battery, 160, 242, 170);
        _battery.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || _battery.SelectedIndex < 0) return;
            _cfg().MouseBatteryStyle = _battery.SelectedIndex;
            UpdateBatteryEnabled();
            Changed();
        };
        _batteryFontLabel.Text = L.T("Schriftgröße:", "Font size:");
        _batteryFontLabel.AutoSize = true;
        Place(p, _batteryFontLabel, 30, 278);
        Place(p, _batteryFont, 160, 274, 60);
        _batteryFontUnit.Text = "px";
        _batteryFontUnit.AutoSize = true;
        Place(p, _batteryFontUnit, 226, 278);
        _batteryFont.ValueChanged += (_, _) =>
        {
            if (_loading) return;
            _cfg().MouseBatteryFontSize = (int)_batteryFont.Value;
            Debounce();
        };
        Check(p, _batteryPercent, L.T("%-Zeichen anzeigen", "Show % sign"), 276, 262);
        Bind(_batteryPercent, v => _cfg().MouseBatteryPercent = v);
        Hint(p, L.T("Für kabellose Razer-Mäuse. Außer bei der Naga Pro muss Razer Synapse 4 laufen.", "For wireless Razer mice. Except for the Naga Pro, Razer Synapse 4 must be running."), 308);


        _startIconLabel.Text = L.T("Startknopf:", "Start button:");
        _startIconLabel.AutoSize = true;
        Place(p, _startIconLabel, 30, 172);
        _startShape.DropDownStyle = _startColor.DropDownStyle = ComboBoxStyle.DropDownList;
        _startShape.Items.AddRange(StartIcon.Shapes);
        _startColor.Items.AddRange(StartIcon.ColorNames);
        Place(p, _startShape, 120, 168, 130);
        Place(p, _startColor, 258, 168, 120);
        _startPreview.Size = new Size(40, 32);
        _startPreview.BackColor = Color.FromArgb(32, 32, 36);
        Place(p, _startPreview, 388, 164, 40, 32);
        _startPreview.Paint += (_, e) =>
        {
            var cfg = _cfg();
            StartIcon.Draw(e.Graphics, _startPreview.ClientRectangle, 22, cfg.StartIconShape,
                StartIcon.ColorFor(cfg.StartIconColor, Fx.AccentLight()));
        };
        _startShape.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || _startShape.SelectedIndex < 0) return;
            _cfg().StartIconShape = _startShape.SelectedIndex;
            _startPreview.Invalidate();
            Changed();
        };
        _startColor.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || _startColor.SelectedIndex < 0) return;
            _cfg().StartIconColor = _startColor.SelectedIndex;
            _startPreview.Invalidate();
            Changed();
        };
    }

    // ---------------- Systemanzeige neben der Uhr ----------------

    private sealed record StatChoice(string Key, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly TextBox[] _statName = { new(), new() };
    private readonly ComboBox[] _statA = { new(), new() };
    private readonly ComboBox[] _statB = { new(), new() };

    private void BuildStats(Control p)
    {
        Check(p, _sysStats, L.T("Systemanzeige neben der Uhr (eigene Taskleiste)", "System info next to the clock (own taskbar)"), 14);
        Bind(_sysStats, v => { _cfg().ShowSysStats = v; UpdateStatsEnabled(); });

        Lbl(p, L.T("Name", "Name"), 14, 52);
        Lbl(p, L.T("Wert 1", "Value 1"), 96, 52);
        Lbl(p, L.T("Wert 2", "Value 2"), 276, 52);
        for (int i = 0; i < 2; i++)
        {
            int y = 72 + i * 34, row = i;
            Place(p, _statName[i], 14, y, 72);
            _statA[i].DropDownStyle = _statB[i].DropDownStyle = ComboBoxStyle.DropDownList;
            _statA[i].DropDownWidth = _statB[i].DropDownWidth = 300;
            Place(p, _statA[i], 96, y, 172);
            Place(p, _statB[i], 276, y, 172);
            _statName[i].TextChanged += (_, _) =>
            {
                if (_loading) return;
                StatRowAt(row).Name = _statName[row].Text.Trim();
                Changed();
            };
            _statA[i].SelectedIndexChanged += (_, _) =>
            {
                if (_loading || _statA[row].SelectedItem is not StatChoice c) return;
                StatRowAt(row).A = c.Key;
                Changed();
            };
            _statB[i].SelectedIndexChanged += (_, _) =>
            {
                if (_loading || _statB[row].SelectedItem is not StatChoice c) return;
                StatRowAt(row).B = c.Key;
                Changed();
            };
        }

        var reload = new Button { Text = L.T("HWiNFO-Sensoren neu laden", "Reload HWiNFO sensors") };
        Place(p, reload, 14, 148, 200, 27);
        reload.Click += (_, _) => LoadStatChoices();

        HintBox(p, L.T("Weitere Werte (Temperaturen, Lüfter, Takt, Watt …) kommen aus HWiNFO: dort in den Sensoren beim gewünschten Wert " +
                    "per Rechtsklick „Report value in Gadget“ aktivieren – wie fürs Stream-Deck-Plugin. HWiNFO muss dafür laufen. " +
                    "Eine Zeile mit leerem Namen und leeren Werten wird ausgeblendet.",
                    "More values (temperatures, fans, clocks, watts …) come from HWiNFO: in its sensors, right-click a value and enable " +
                    "\"Report value in Gadget\" – just like for the Stream Deck plugin. HWiNFO has to be running. " +
                    "A row with an empty name and empty values is hidden."), 186, 96);
    }

    private StatRow StatRowAt(int i)
    {
        var rows = _cfg().StatRows;
        while (rows.Count <= i) rows.Add(new StatRow());
        return rows[i];
    }

    private void LoadStatChoices()
    {
        bool was = _loading;
        _loading = true;
        var choices = SysStats.Choices().Select(c => new StatChoice(c.key, c.name)).ToList();
        for (int i = 0; i < 2; i++)
        {
            var row = StatRowAt(i);
            _statName[i].Text = row.Name;
            Fill(_statA[i], row.A);
            Fill(_statB[i], row.B);
        }
        _loading = was;
        UpdateStatsEnabled();

        void Fill(ComboBox box, string key)
        {
            box.Items.Clear();
            box.Items.AddRange(choices.ToArray<object>());
            var sel = choices.FirstOrDefault(c => c.Key == key);
            if (sel == null && key.Length > 0)
            {
                sel = new StatChoice(key, key.StartsWith("hw:") ? $"HWiNFO: {key[3..]} " + L.T("(nicht gefunden)", "(not found)") : key);
                box.Items.Add(sel);
            }
            box.SelectedItem = sel ?? choices[0];
        }
    }

    private void UpdateStatsEnabled()
    {
        bool on = _sysStats.Checked;
        for (int i = 0; i < 2; i++) _statName[i].Enabled = _statA[i].Enabled = _statB[i].Enabled = on;
    }

    private void BuildRules(Control p)
    {
        Hint(p, L.T("Diese Programme öffnen sich immer auf der gewählten Hälfte (dort maximiert) – ", "These programs always open on the chosen half or column – ") +
                L.T("auch nach einem Neustart.", "even after a restart."), 10, SystemColors.ControlText);
        _rules.View = View.Details;
        _rules.FullRowSelect = true;
        _rules.MultiSelect = false;
        _rules.HideSelection = false;
        _rules.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _rules.Columns.Add(L.T("Programm", "Program"), 175);
        _rules.Columns.Add(L.T("Platz", "Place"), 105);
        Place(p, _rules, 12, 50, 300, 222);
        _ruleAddFile.Text = L.T("Hinzufügen …", "Add …");
        Place(p, _ruleAddFile, 322, 50, 120, 27);
        _ruleAddRunning.Text = L.T("Laufendes Programm ▾", "Running program ▾");
        Place(p, _ruleAddRunning, 322, 83, 120, 27);
        _ruleRemove.Text = L.T("Entfernen", "Remove");
        Place(p, _ruleRemove, 322, 116, 120, 27);
        _ruleSideLabel.Text = L.T("Hälfte:", "Half:");
        _ruleSideLabel.AutoSize = true;
        Place(p, _ruleSideLabel, 322, 158);
        _ruleSide.DropDownStyle = ComboBoxStyle.DropDownList;
        _ruleSide.Items.AddRange(new object[] { L.T("Links", "Left"), L.T("Rechts", "Right") });
        Place(p, _ruleSide, 322, 176, 120);
        _ruleSlotLabel.Text = L.T("Platz:", "Place:");
        _ruleSlotLabel.AutoSize = true;
        Place(p, _ruleSlotLabel, 322, 208);
        _ruleSlot.DropDownStyle = ComboBoxStyle.DropDownList;
        _ruleSlot.Items.AddRange(new object[] { L.T("Ganze Hälfte", "Whole half"), L.T("Linke Spalte", "Left column"), L.T("Rechte Spalte", "Right column") });
        Place(p, _ruleSlot, 322, 226, 120);
        Check(p, _remember, L.T("Andere Programme öffnen sich dort, wo sie zuletzt angedockt waren",
                                "Other programs open where they were last docked"), 280);
        Hint(p, L.T("Doppelklick auf einen Eintrag wechselt die Hälfte.", "Double-click an entry to switch the half."), 308);
    }

    private void BuildGames(Control p)
    {
        Lbl(p, L.T("Spiele laufen auf der:", "Games run on the:"), 12, 18);
        _gameSide.DropDownStyle = ComboBoxStyle.DropDownList;
        _gameSide.Items.AddRange(new object[] { L.T("linken Hälfte", "left half"), L.T("rechten Hälfte", "right half") });
        Place(p, _gameSide, 150, 14, 140);
        Check(p, _clip, L.T("Maus im Spiel festhalten", "Keep mouse inside the game"), 46);
        Lbl(p, L.T("Gespeicherte Spiele:", "Saved games:"), 12, 74);
        _games.IntegralHeight = false;
        Place(p, _games, 12, 94, 300, 170);
        _addFile.Text = L.T("Hinzufügen …", "Add …");
        Place(p, _addFile, 322, 94, 120, 27);
        _addRunning.Text = L.T("Laufendes Programm ▾", "Running program ▾");
        Place(p, _addRunning, 322, 127, 120, 27);
        _remove.Text = L.T("Entfernen", "Remove");
        Place(p, _remove, 322, 160, 120, 27);
        Check(p, _gameFull, L.T("Ausgewähltes Spiel über den ganzen Monitor (z. B. 32:9)", "Selected game on the whole monitor (e.g. 32:9)"), 272);
        Hint(p, L.T("Tipp: Im Spiel „Randlos“ oder „Fenster“ wählen und Strg+Alt+G drücken – ", "Tip: choose \"Borderless\" or \"Windowed\" in the game and press Ctrl+Alt+G – ") +
                L.T("dann wird es hier gespeichert.", "it will then be saved here."), 302);
    }

    private static void BuildKeys(Control p)
    {
        var keys = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            MultiSelect = false,
            TabStop = false,
        };
        keys.Columns.Add(L.T("Kürzel", "Shortcut"), 120);
        keys.Columns.Add(L.T("Aktion", "Action"), 286);
        foreach (var (k, a) in new[]
                 {
                     ("Win+← / Win+→", L.T("In linke / rechte Spalte der Hälfte, weiter zur Nachbarhälfte", "Into left / right column of the half, on to the next half")),
                     ("Win+↑", L.T("Ganze Hälfte", "Whole half")),
                     ("Win+↓", L.T("Ursprüngliche Größe bzw. minimieren", "Original size or minimize")),
                     ("Win+Shift+← / →", L.T("Fenster auf die andere Hälfte", "Window to the other half")),
                     (L.T("Strg+Alt+← / →", "Ctrl+Alt+← / →"), L.T("Fenster auf die linke / rechte Hälfte", "Window to the left / right half")),
                     (L.T("Strg+Alt+↑", "Ctrl+Alt+↑"), L.T("Auf Hälfte maximieren / zurück", "Maximize to half / back")),
                     (L.T("Strg+Alt+↓", "Ctrl+Alt+↓"), L.T("Ursprüngliche Größe wiederherstellen", "Restore original size")),
                     (L.T("Strg+Alt+G", "Ctrl+Alt+G"), L.T("Aktives Programm als Spiel speichern / entfernen", "Save / remove active program as game")),
                     (L.T("Strg+Alt+C", "Ctrl+Alt+C"), L.T("Maus im Spiel festhalten an / aus", "Keep mouse in game on / off")),
                     (L.T("Strg+Alt+F1 … F9", "Ctrl+Alt+F1 … F9"), L.T("Szene aufrufen (unter „Szenen“ festlegen)", "Open a scene (set it under \"Scenes\")")),
                     ("Win+1 … Win+9", L.T("App an Position 1–9 (eigene Taskleiste)", "App at position 1–9 (own taskbar)")),
                 })
            keys.Items.Add(new ListViewItem(new[] { k, a }));
        Place(p, keys, 12, 12, 428, 320);
    }

    // ---------------- Aufbau-Helfer ----------------

    private static TabPage Page(TabControl tabs, string title)
    {
        var page = new TabPage(title) { UseVisualStyleBackColor = true };
        tabs.TabPages.Add(page);
        return page;
    }

    private static void Lbl(Control parent, string text, int x, int y) =>
        Place(parent, new Label { Text = text, AutoSize = true }, x, y);

    private static void Check(Control parent, CheckBox box, string text, int y, int x = 12)
    {
        box.Text = text;
        box.AutoSize = true;
        Place(parent, box, x, y);
    }

    private static void Hint(Control parent, string text, int y, Color? color = null) =>
        Place(parent, new Label
        {
            Text = text,
            ForeColor = color ?? SystemColors.GrayText,
            AutoSize = false,
        }, 12, y, 428, 36);

    private static void HintBox(Control parent, string text, int y, int h) =>
        Place(parent, new Label { Text = text, ForeColor = SystemColors.GrayText, AutoSize = false }, 12, y, 428, h);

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

        // Allgemein
        _split.ValueChanged += (_, _) =>
        {
            UpdateSplitLabel();
            if (_loading) return;
            _cfg().SplitRatio = _split.Value / 100.0;
            Debounce();
        };
        Bind(_maximize, v => _cfg().InterceptMaximize = v);
        Bind(_halfFull, v => { _cfg().HalfFullscreen = v; _blackout.Enabled = v; _overBar.Enabled = v; });
        Bind(_overBar, v => _cfg().FullscreenOverTaskbar = v);
        Bind(_blackout, v => _cfg().BlackoutOtherHalf = v);
        Bind(_winArrows, v => _cfg().WinArrowKeys = v);
        Bind(_dragDock, v => _cfg().DragDock = v);
        Bind(_restoreLayout, v => _cfg().RestoreLayout = v);

        // Taskleiste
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
        Bind(_blur, v => _cfg().TaskbarBlur = v);

        // Programme
        _ruleAddFile.Click += (_, _) =>
        {
            var exe = PickExe(L.T("Programm auswählen", "Choose program"));
            if (exe != null) AddRule(exe);
        };
        _ruleAddRunning.Click += (_, _) => ShowRunningMenu(_ruleAddRunning,
            exe => _cfg().FindRule(exe) == null, AddRule);
        _ruleRemove.Click += (_, _) => RemoveSelectedRule();
        _rules.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) RemoveSelectedRule(); };
        _rules.SelectedIndexChanged += (_, _) => UpdateRuleControls();
        _rules.DoubleClick += (_, _) =>
        {
            if (SelectedRule() is { } rule) SetRuleSide(rule, !rule.OnLeft);
        };
        _ruleSlot.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || SelectedRule() is not { } rule) return;
            rule.Slot = ((SlotKind)_ruleSlot.SelectedIndex).ToString();
            ReloadRules(rule);
            Changed();
            RuleChanged?.Invoke(rule.Exe);
        };
        Bind(_remember, v => _cfg().RememberPlaces = v);
        _ruleSide.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || SelectedRule() is not { } rule) return;
            bool left = _ruleSide.SelectedIndex == 0;
            if (rule.OnLeft != left) SetRuleSide(rule, left);
        };

        // Spiele
        _gameSide.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading) { _cfg().GameSide = _gameSide.SelectedIndex == 1 ? "Right" : "Left"; Changed(); }
        };
        Bind(_clip, v => _cfg().ClipCursorInGames = v);
        _addFile.Click += (_, _) =>
        {
            var exe = PickExe(L.T("Spiel auswählen", "Choose game"));
            if (exe != null) AddGame(exe);
        };
        _addRunning.Click += (_, _) => ShowRunningMenu(_addRunning, exe => !_cfg().IsGame(exe), AddGame);
        _remove.Click += (_, _) => RemoveSelectedGame();
        _games.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) RemoveSelectedGame(); };
        _games.SelectedIndexChanged += (_, _) => UpdateGameControls();
        _gameFull.CheckedChanged += (_, _) =>
        {
            if (_loading || _games.SelectedItem is not GameItem item) return;
            var cfg = _cfg();
            cfg.FullMonitorGames.RemoveAll(g => AppConfig.Normalize(g) == item.Exe);
            if (_gameFull.Checked) cfg.FullMonitorGames.Add(item.Exe);
            ReloadGames();
            Changed();
        };

        // Sichern / Laden
        _export.Click += (_, _) => ExportSettings();
        _import.Click += (_, _) => ImportSettings();
        _report.Click += (_, _) => ReportRequested?.Invoke();

        // Unten
        _autostart.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            Autostart.Set(_autostart.Checked);
            _cfg().FastStart = Autostart.FastStart; // sonst schreibt das nächste Speichern den alten Stand zurück
            _loading = true;
            _autostart.Checked = Autostart.IsEnabled; // Admin-Abfrage abgelehnt → bleibt eingeschaltet
            _fastStart.Checked = Autostart.FastStart;
            _fastStart.Enabled = _autostart.Checked;
            _loading = false;
        };
        _fastStart.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            bool want = _fastStart.Checked;
            Cursor = Cursors.WaitCursor;
            bool ok = Autostart.SetFast(want);
            Cursor = Cursors.Default;
            _cfg().FastStart = Autostart.FastStart; // laufende Einstellungen nicht überschreiben
            _loading = true;
            _fastStart.Checked = Autostart.FastStart;
            _loading = false;
            if (!ok)
                MessageBox.Show(this, L.T("Das hat nicht geklappt – wurde die Admin-Abfrage abgelehnt?",
                                          "That didn't work – was the admin prompt declined?"),
                    "SplitDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else if (want && !Environment.IsPrivilegedProcess)
                _status.Text = L.T("Schneller Start aktiv – Adminrechte ab der nächsten Anmeldung",
                                   "Fast start active – admin rights from next sign-in");
        };
        Bind(_autoUpdate, v => _cfg().AutoUpdate = v);
        _checkUpdate.Click += (_, _) => UpdateCheckRequested?.Invoke();
    }

    private void Bind(CheckBox box, Action<bool> apply) =>
        box.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            apply(box.Checked);
            Changed();
        };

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

    private string? PickExe(string title)
    {
        using var dlg = new OpenFileDialog { Title = title, Filter = "Programme (*.exe)|*.exe" };
        return dlg.ShowDialog(this) == DialogResult.OK ? Path.GetFileName(dlg.FileName) : null;
    }

    private void ShowRunningMenu(Control anchor, Func<string, bool> include, Action<string> add)
    {
        var menu = new ContextMenuStrip();
        foreach (var exe in _runningExes().Where(include).OrderBy(e => e))
        {
            var name = exe;
            menu.Items.Add(name, null, (_, _) => add(name));
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new ToolStripMenuItem(L.T("Keine weiteren Programme offen", "No other programs open")) { Enabled = false });
        menu.Closed += (_, _) => BeginInvoke(new Action(menu.Dispose));
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    // ---- Programme ----

    private AppRule? SelectedRule() =>
        _rules.SelectedItems.Count == 1 ? _rules.SelectedItems[0].Tag as AppRule : null;

    private void AddRule(string exe)
    {
        var cfg = _cfg();
        exe = AppConfig.Normalize(exe);
        var rule = cfg.FindRule(exe);
        if (rule == null)
        {
            // Standard: die Hälfte, die nicht für Spiele reserviert ist
            rule = new AppRule { Exe = exe, Side = cfg.GamesOnLeft ? "Right" : "Left" };
            cfg.AppRules.Add(rule);
        }
        ReloadRules(rule);
        Changed();
        RuleChanged?.Invoke(exe);
    }

    private void SetRuleSide(AppRule rule, bool left)
    {
        rule.Side = left ? "Left" : "Right";
        ReloadRules(rule);
        Changed();
        RuleChanged?.Invoke(rule.Exe);
    }

    private void RemoveSelectedRule()
    {
        if (SelectedRule() is not { } rule) return;
        _cfg().AppRules.Remove(rule);
        ReloadRules(null);
        Changed();
    }

    private void ReloadRules(AppRule? select)
    {
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            _rules.BeginUpdate();
            _rules.Items.Clear();
            foreach (var r in _cfg().AppRules.OrderBy(r => r.Exe, StringComparer.OrdinalIgnoreCase))
            {
                var side = r.OnLeft ? L.T("Links", "Left") : L.T("Rechts", "Right");
                var col = r.Kind switch
                {
                    SlotKind.ColLeft => L.T(" · linke Spalte", " · left column"),
                    SlotKind.ColRight => L.T(" · rechte Spalte", " · right column"),
                    _ => ""
                };
                var item = new ListViewItem(new[] { r.Exe, side + col }) { Tag = r };
                _rules.Items.Add(item);
                if (ReferenceEquals(r, select)) item.Selected = true;
            }
            _rules.EndUpdate();
            UpdateRuleControls();
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void UpdateRuleControls()
    {
        var rule = SelectedRule();
        _ruleRemove.Enabled = _ruleSide.Enabled = _ruleSideLabel.Enabled = rule != null;
        _ruleSlot.Enabled = _ruleSlotLabel.Enabled = rule != null;
        bool wasLoading = _loading;
        _loading = true;
        _ruleSide.SelectedIndex = rule == null ? -1 : rule.OnLeft ? 0 : 1;
        _ruleSlot.SelectedIndex = rule == null ? -1 : (int)rule.Kind;
        _loading = wasLoading;
    }

    // ---- Spiele ----

    private void AddGame(string exe)
    {
        var cfg = _cfg();
        exe = AppConfig.Normalize(exe);
        if (!cfg.IsGame(exe)) cfg.Games.Add(exe);
        ReloadGames();
        Changed();
    }

    private void RemoveSelectedGame()
    {
        if (_games.SelectedItem is not GameItem item) return;
        var cfg = _cfg();
        cfg.Games.RemoveAll(g => AppConfig.Normalize(g) == item.Exe);
        cfg.FullMonitorGames.RemoveAll(g => AppConfig.Normalize(g) == item.Exe);
        ReloadGames();
        Changed();
    }

    private void UpdateGameControls()
    {
        var item = _games.SelectedItem as GameItem;
        _remove.Enabled = _gameFull.Enabled = item != null;
        bool wasLoading = _loading;
        _loading = true;
        _gameFull.Checked = item?.Full ?? false;
        _loading = wasLoading;
    }

    // ---- Sichern / Laden ----

    private void ExportSettings()
    {
        using var dlg = new SaveFileDialog
        {
            Title = L.T("Einstellungen sichern", "Back up settings"),
            Filter = "SplitDesk-Einstellungen (*.json)|*.json",
            FileName = $"SplitDesk-Einstellungen-{DateTime.Now:yyyy-MM-dd}.json",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _cfg().SaveTo(dlg.FileName);
            MessageBox.Show(this, L.T("Einstellungen gesichert.", "Settings backed up."), "SplitDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, L.T("Sichern fehlgeschlagen:\n", "Backup failed:\n") + ex.Message, "SplitDesk", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ImportSettings()
    {
        using var dlg = new OpenFileDialog
        {
            Title = L.T("Einstellungen laden", "Load settings"),
            Filter = "SplitDesk-Einstellungen (*.json)|*.json",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var loaded = AppConfig.LoadFrom(dlg.FileName);
        if (loaded == null)
        {
            MessageBox.Show(this, L.T("Die Datei enthält keine gültigen SplitDesk-Einstellungen.", "The file contains no valid SplitDesk settings."), "SplitDesk",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (MessageBox.Show(this, L.T("Aktuelle Einstellungen durch die gesicherten ersetzen?", "Replace current settings with the backed up ones?"), "SplitDesk",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        ImportRequested?.Invoke(loaded);
    }

    private void UpdateSplitLabel() =>
        _splitValue.Text = $"{_split.Value} % | {100 - _split.Value} %";

    private void UpdateBatteryEnabled() =>
        _batteryFont.Enabled = _batteryFontLabel.Enabled = _batteryFontUnit.Enabled = _batteryPercent.Enabled = _battery.SelectedIndex == 2;

    private void UpdateEnabled()
    {
        bool own = _ownBar.Checked;
        _barSide.Enabled = _barHeight.Enabled = own;
        _barSideLabel.Enabled = _barHeightLabel.Enabled = _barHeightUnit.Enabled = own;
        _transp.Enabled = _transpLabel.Enabled = _transpValue.Enabled = _blur.Enabled = _peek.Enabled = own;
        _ownStart.Enabled = own;
        _startShape.Enabled = _startColor.Enabled = _startIconLabel.Enabled = own;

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
            _blackout.Checked = cfg.BlackoutOtherHalf;
            _blackout.Enabled = cfg.HalfFullscreen;
            _overBar.Checked = cfg.FullscreenOverTaskbar;
            _overBar.Enabled = cfg.HalfFullscreen;
            _winArrows.Checked = cfg.WinArrowKeys;
            _dragDock.Checked = cfg.DragDock;
            _restoreLayout.Checked = cfg.RestoreLayout;
            _remember.Checked = cfg.RememberPlaces;
            _ownBar.Checked = cfg.HideWindowsTaskbar;
            _ownStart.Checked = cfg.OwnStartMenu;
            _battery.SelectedIndex = Math.Clamp(cfg.MouseBatteryStyle, 0, 2);
            _batteryFont.Value = Math.Clamp(cfg.MouseBatteryFontSize, 8, 16);
            _batteryPercent.Checked = cfg.MouseBatteryPercent;
            UpdateBatteryEnabled();
            _sysStats.Checked = cfg.ShowSysStats;
            LoadStatChoices();
            _startShape.SelectedIndex = Math.Clamp(cfg.StartIconShape, 0, StartIcon.Shapes.Length - 1);
            _startColor.SelectedIndex = Math.Clamp(cfg.StartIconColor, 0, StartIcon.ColorNames.Length - 1);
            _startPreview.Invalidate();
            _barSide.SelectedIndex = cfg.BarOnLeft && cfg.BarOnRight ? 0 : cfg.BarOnLeft ? 1 : 2;
            _barHeight.Value = Math.Clamp(cfg.TaskbarHeight, (int)_barHeight.Minimum, (int)_barHeight.Maximum);
            _transp.Value = Math.Clamp(cfg.TaskbarTransparency, 0, 100);
            _transpValue.Text = $"{_transp.Value} %";
            _blur.Checked = cfg.TaskbarBlur;
            _peek.Checked = cfg.PeekPreview;
            _gameSide.SelectedIndex = cfg.GamesOnLeft ? 0 : 1;
            _clip.Checked = cfg.ClipCursorInGames;
            _autostart.Checked = Autostart.IsEnabled;
            _fastStart.Checked = cfg.FastStart;
            _fastStart.Enabled = _autostart.Checked;
            _autoUpdate.Checked = cfg.AutoUpdate;
            ReloadGames();
            Scenes.Reload();
            ReloadRules(SelectedRule());
            UpdateEnabled();
        }
        finally
        {
            _loading = false;
        }
    }

    public void ReloadGames()
    {
        var cfg = _cfg();
        var selected = (_games.SelectedItem as GameItem)?.Exe;
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            _games.BeginUpdate();
            _games.Items.Clear();
            foreach (var g in cfg.Games.Select(AppConfig.Normalize).Distinct().OrderBy(g => g))
            {
                var item = new GameItem(g, cfg.IsFullMonitorGame(g));
                _games.Items.Add(item);
                if (g == selected) _games.SelectedItem = item;
            }
            _games.EndUpdate();
        }
        finally
        {
            _loading = wasLoading;
        }
        UpdateGameControls();
    }

    public void SetUpdateStatus(string text, bool busy = false, int percent = -1)
    {
        _updateBar.Percent = percent;
        _updateBar.Visible = percent >= 0;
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
