namespace SplitDesk;

/// <summary>Einstellungen → Szenen.</summary>
internal sealed class SceneTab
{
    private readonly Func<AppConfig> _cfg;
    private readonly ListBox _list = new();
    private readonly ListView _windows = new();
    private readonly Button _save = new(), _apply = new(), _update = new(), _rename = new(), _remove = new(), _removeWindow = new(), _deck = new();
    private readonly CheckBox _minimize = new();
    private readonly ComboBox _hotkey = new();
    private readonly Label _hotkeyLabel = new(), _deckText = new(), _windowsLabel = new();
    private bool _loading;

    /// <summary>Szene anwenden.</summary>
    public event Action<Scene>? ApplyRequested;

    /// <summary>Aktuelle Anordnung speichern: neuer Name oder bestehende Szene überschreiben.</summary>
    public event Action<string>? SaveRequested;
    public event Action<Scene>? UpdateRequested;

    /// <summary>Name, Tastenkürzel oder Liste geändert.</summary>
    public event Action? Changed;

    private sealed record Item(Scene Scene)
    {
        public override string ToString() => Scene.Name + (Scene.Hotkey > 0 ? $"   ({HotkeyName(Scene.Hotkey)})" : "");
    }

    public static string HotkeyName(int n) => L.T("Strg+Alt+F", "Ctrl+Alt+F") + n;

    private Scene? Selected => (_list.SelectedItem as Item)?.Scene;

    public SceneTab(Control p, Func<AppConfig> cfg)
    {
        _cfg = cfg;

        Add(p, new Label
        {
            Text = L.T("Ordne deine Fenster an und speichere sie als Szene. Beim Aufrufen startet SplitDesk fehlende Programme und legt alles wieder an seinen Platz.",
                       "Arrange your windows and save them as a scene. When you open it, SplitDesk starts missing programs and puts everything back in place."),
        }, 12, 10, 428, 34);

        _list.IntegralHeight = false;
        Add(p, _list, 12, 50, 268, 118);
        _save.Text = L.T("Anordnung speichern …", "Save arrangement …");
        Add(p, _save, 290, 49, 150, 27);
        _apply.Text = L.T("Aufrufen", "Open");
        Add(p, _apply, 290, 80, 72, 27);
        _update.Text = L.T("Ersetzen", "Replace");
        Add(p, _update, 368, 80, 72, 27);
        _rename.Text = L.T("Name …", "Name …");
        Add(p, _rename, 290, 111, 72, 27);
        _remove.Text = L.T("Löschen", "Delete");
        Add(p, _remove, 368, 111, 72, 27);
        _hotkeyLabel.Text = L.T("Kürzel:", "Key:");
        _hotkeyLabel.AutoSize = true;
        Add(p, _hotkeyLabel, 288, 147);
        _hotkey.DropDownStyle = ComboBoxStyle.DropDownList;
        _hotkey.Items.Add(L.T("keins", "none"));
        for (int i = 1; i <= 9; i++) _hotkey.Items.Add(HotkeyName(i));
        Add(p, _hotkey, 336, 143, 104);

        _windowsLabel.Text = L.T("Programme der Szene (Haken = starten, wenn nicht offen):", "Programs in this scene (checked = start if not open):");
        _windowsLabel.AutoSize = true;
        Add(p, _windowsLabel, 12, 176);
        _windows.View = View.Details;
        _windows.CheckBoxes = true;
        _windows.FullRowSelect = true;
        _windows.MultiSelect = false;
        _windows.HideSelection = false;
        _windows.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _windows.Columns.Add(L.T("Programm", "Program"), 160);
        _windows.Columns.Add(L.T("Platz", "Place"), 138);
        Add(p, _windows, 12, 195, 324, 106);
        _removeWindow.Text = L.T("Entfernen", "Remove");
        Add(p, _removeWindow, 346, 194, 94, 27);
        _minimize.Text = L.T("Alle anderen Fenster minimieren", "Minimize all other windows");
        _minimize.AutoSize = true;
        Add(p, _minimize, 12, 307);

        _deck.Text = L.T("Stream-Deck-Plugin installieren", "Install Stream Deck plugin");
        Add(p, _deck, 12, 335, 200, 27);
        _deckText.AutoSize = false;
        _deckText.ForeColor = SystemColors.GrayText;
        Add(p, _deckText, 220, 333, 222, 34);

        _save.Click += (_, _) =>
        {
            var name = Ask(p, L.T("Name der Szene:", "Name of the scene:"), "");
            if (name == null) return;
            if (_cfg().Scenes.Any(s => s.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) && !Confirm(p, name)) return;
            SaveRequested?.Invoke(name);
            Reload(name);
        };
        _update.Click += (_, _) =>
        {
            if (Selected is not { } s || !Confirm(p, s.Name)) return;
            UpdateRequested?.Invoke(s);
            Reload(s.Name);
        };
        _apply.Click += (_, _) => { if (Selected is { } s) ApplyRequested?.Invoke(s); };
        _list.DoubleClick += (_, _) => { if (Selected is { } s) ApplyRequested?.Invoke(s); };
        _rename.Click += (_, _) =>
        {
            if (Selected is not { } s) return;
            var name = Ask(p, L.T("Neuer Name:", "New name:"), s.Name);
            if (name == null || name == s.Name) return;
            if (_cfg().Scenes.Any(x => x != s && x.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)))
            {
                MessageBox.Show(p.FindForm(), L.T("Diesen Namen gibt es schon.", "That name is already taken."), "SplitDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            s.Name = name;
            Commit(s);
        };
        _remove.Click += (_, _) =>
        {
            if (Selected is not { } s) return;
            if (MessageBox.Show(p.FindForm(), L.T($"Szene „{s.Name}“ löschen?", $"Delete scene \"{s.Name}\"?"), "SplitDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _cfg().Scenes.Remove(s);
            Commit(null);
        };
        _hotkey.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || Selected is not { } s) return;
            foreach (var other in _cfg().Scenes.Where(o => o != s && o.Hotkey == _hotkey.SelectedIndex)) other.Hotkey = 0; // jedes Kürzel nur einmal
            s.Hotkey = _hotkey.SelectedIndex;
            Commit(s);
        };
        _minimize.CheckedChanged += (_, _) =>
        {
            if (_loading || Selected is not { } s) return;
            s.MinimizeOthers = _minimize.Checked;
            Changed?.Invoke();
        };
        _windows.ItemChecked += (_, e) =>
        {
            if (_loading || e.Item?.Tag is not SceneWindow w || w.Start == e.Item.Checked) return;
            if (Selected is { } s)
                foreach (var same in s.Windows.Where(x => x.Key == w.Key)) same.Start = e.Item.Checked;
            Changed?.Invoke();
            // Mehrere Fenster desselben Programms gemeinsam; erst nach dem Ereignis neu aufbauen
            _windows.BeginInvoke(new Action(ShowSelected));
        };
        _removeWindow.Click += (_, _) => RemoveWindow();
        _windows.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) RemoveWindow(); };
        _windows.SelectedIndexChanged += (_, _) => _removeWindow.Enabled = _windows.SelectedItems.Count > 0;
        _list.SelectedIndexChanged += (_, _) => { if (!_loading) ShowSelected(); };
        _deck.Click += (_, _) => InstallDeck(p);
    }

    private void RemoveWindow()
    {
        if (Selected is not { } s || _windows.SelectedItems.Count == 0 || _windows.SelectedItems[0].Tag is not SceneWindow w) return;
        s.Windows.Remove(w);
        Commit(s);
    }

    private void Commit(Scene? select)
    {
        Changed?.Invoke();
        Reload(select?.Name);
    }

    public void Reload(string? select = null)
    {
        select ??= Selected?.Name;
        _loading = true;
        try
        {
            _list.Items.Clear();
            foreach (var s in _cfg().Scenes)
            {
                int i = _list.Items.Add(new Item(s));
                if (s.Name == select) _list.SelectedIndex = i;
            }
            if (_list.SelectedIndex < 0 && _list.Items.Count > 0) _list.SelectedIndex = 0;
        }
        finally { _loading = false; }
        ShowSelected();

        _deck.Enabled = DeckPlugin.SoftwareFound;
        _deckText.Text = !DeckPlugin.SoftwareFound ? L.T("Stream-Deck-Software nicht gefunden.", "Stream Deck software not found.")
            : DeckPlugin.Installed ? L.T("Installiert. Aktion „SplitDesk → Szene“ auf eine Taste ziehen.", "Installed. Drag \"SplitDesk → Scene\" onto a key.")
            : L.T("Szenen per Stream-Deck-Taste aufrufen.", "Open scenes with a Stream Deck key.");
        _deck.Text = DeckPlugin.Installed ? L.T("Stream-Deck-Plugin erneuern", "Reinstall Stream Deck plugin") : L.T("Stream-Deck-Plugin installieren", "Install Stream Deck plugin");
    }

    private void ShowSelected()
    {
        bool was = _loading;
        _loading = true;
        try
        {
            var s = Selected;
            _apply.Enabled = _update.Enabled = _rename.Enabled = _remove.Enabled = _hotkey.Enabled = _hotkeyLabel.Enabled = _minimize.Enabled = _windows.Enabled = s != null;
            _removeWindow.Enabled = false;
            _hotkey.SelectedIndex = Math.Clamp(s?.Hotkey ?? 0, 0, 9);
            _minimize.Checked = s?.MinimizeOthers ?? true;
            _windows.BeginUpdate();
            _windows.Items.Clear();
            foreach (var w in s?.Windows ?? new())
                _windows.Items.Add(new ListViewItem(new[] { w.Name, w.PlaceText() }) { Tag = w, Checked = w.Start });
            _windows.EndUpdate();
        }
        finally { _loading = was; }
    }

    private void InstallDeck(Control p)
    {
        try
        {
            bool restart = DeckPlugin.Install();
            Reload();
            MessageBox.Show(p.FindForm(),
                (restart ? L.T("Plugin installiert.\n\nBitte Stream Deck einmal neu starten (Rechtsklick auf das Symbol neben der Uhr → beenden, dann wieder öffnen).\n\n",
                               "Plugin installed.\n\nPlease restart Stream Deck once (right-click its icon next to the clock → quit, then open it again).\n\n")
                         : L.T("Plugin ist auf dem neuesten Stand.\n\n", "The plugin is up to date.\n\n")) +
                L.T("Dann rechts in der Liste „SplitDesk → Szene“ auf eine Taste ziehen und unten die Szene auswählen.",
                    "Then drag \"SplitDesk → Scene\" from the list onto a key and choose the scene below."),
                "SplitDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            Log.Write("Stream-Deck-Plugin: " + ex);
            MessageBox.Show(p.FindForm(), L.T("Plugin konnte nicht installiert werden:\n", "Could not install the plugin:\n") + ex.Message, "SplitDesk", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static bool Confirm(Control p, string name) =>
        MessageBox.Show(p.FindForm(), L.T($"Szene „{name}“ mit der jetzigen Anordnung überschreiben?", $"Overwrite scene \"{name}\" with the current arrangement?"),
            "SplitDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    /// <summary>Kurze Texteingabe. null = abgebrochen oder leer.</summary>
    public static string? Ask(Control? owner, string label, string value)
    {
        using var f = new Form
        {
            Text = L.T("SplitDesk – Szene", "SplitDesk – Scene"),
            Icon = AppIcon.Get(),
            Font = new Font("Segoe UI", 9f),
            AutoScaleDimensions = new SizeF(96f, 96f),
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            TopMost = owner == null,
            StartPosition = owner == null ? FormStartPosition.Manual : FormStartPosition.CenterParent,
            ClientSize = new Size(320, 104),
        };
        var box = new TextBox { Text = value, MaxLength = 40 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
        var cancel = new Button { Text = L.T("Abbrechen", "Cancel"), DialogResult = DialogResult.Cancel };
        Add(f, new Label { Text = label, AutoSize = true }, 12, 12);
        Add(f, box, 12, 34, 296);
        Add(f, ok, 118, 68, 92, 27);
        Add(f, cancel, 216, 68, 92, 27);
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        Theme.Apply(f);
        if (owner == null)
        {
            // Mittig auf der Hälfte mit der Maus, nicht auf der Trennlinie
            var scr = Screen.FromPoint(Cursor.Position).Bounds;
            f.Load += (_, _) => f.Location = new Point(Math.Clamp(Cursor.Position.X - f.Width / 2, scr.Left, scr.Right - f.Width), scr.Top + (scr.Height - f.Height) / 2);
            f.Shown += (_, _) => Win.ForceActivate(f.Handle);
        }
        var result = owner == null ? f.ShowDialog() : f.ShowDialog(owner.FindForm());
        var text = box.Text.Trim();
        return result == DialogResult.OK && text.Length > 0 ? text : null;
    }

    private static void Add(Control parent, Control c, int x, int y, int w = 0, int h = 0)
    {
        c.Location = new Point(x, y);
        if (w > 0) c.Width = w;
        if (h > 0) c.Height = h;
        parent.Controls.Add(c);
    }
}
