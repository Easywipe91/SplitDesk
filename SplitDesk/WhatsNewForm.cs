namespace SplitDesk;

/// <summary>Kleines Fenster "Was ist neu" nach einem automatischen Update.</summary>
internal sealed class WhatsNewForm : Form
{
    public WhatsNewForm(string version, string notes)
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = L.T("SplitDesk – Was ist neu", "SplitDesk – What's new");
        Icon = AppIcon.Get();
        Font = new Font("Segoe UI", 9f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(480, 360);

        var title = new Label
        {
            Text = L.T($"SplitDesk wurde auf Version {version} aktualisiert.", $"SplitDesk was updated to version {version}."),
            Font = new Font("Segoe UI", 11f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(14, 12),
        };
        var text = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Text = notes,
            Location = new Point(14, 44),
            Size = new Size(452, 266),
            BackColor = SystemColors.Window,
            TabStop = false,
        };
        var ok = new Button
        {
            Text = "OK",
            DialogResult = DialogResult.OK,
            Location = new Point(366, 322),
            Size = new Size(100, 27),
        };
        ok.Click += (_, _) => Close();
        AcceptButton = ok;
        CancelButton = ok;
        Controls.AddRange(new Control[] { title, text, ok });
        ResumeLayout(false);
        PerformLayout();
        Theme.Apply(this); // dunkles Design, wenn Windows auf „Dunkel“ steht
    }
}
