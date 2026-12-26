using System.Collections.Specialized;
using System.ComponentModel;
using ManagedShell.WindowsTray;
using MsNotifyIcon = ManagedShell.WindowsTray.NotifyIcon;

namespace SplitDesk;

/// <summary>
/// Fängt die Tray-Symbole aller Programme ab (über ManagedShell), damit die eigene Taskleiste
/// sie anzeigen kann. Läuft nur, solange die eigene Taskleiste aktiv ist.
/// </summary>
internal sealed class TrayHost : IDisposable
{
    private NotificationArea? _area;
    private readonly Dictionary<MsNotifyIcon, Bitmap?> _images = new();
    private readonly HashSet<MsNotifyIcon> _subscribed = new();

    public event Action? Changed;

    private const uint WM_COPYDATA = 0x004A, WM_COPYGLOBALDATA = 0x0049, MSGFLT_ADD = 1, MSGFLT_ALLOW = 1;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilter(uint msg, uint flag);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr info);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SendNotifyMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    /// <summary>Tray-Fenster von SplitDesk für Meldungen normaler Programme öffnen und alle bitten, ihre Symbole neu zu melden.</summary>
    private static void AllowTrayMessages()
    {
        int n = 0;
        Native.EnumWindows((h, _) =>
        {
            if (Win.IsOwnProcess(h) && Win.ClassName(h) is "Shell_TrayWnd" or "TrayNotifyWnd" or "Shell_SecondaryTrayWnd")
            {
                ChangeWindowMessageFilterEx(h, WM_COPYDATA, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(h, WM_COPYGLOBALDATA, MSGFLT_ALLOW, IntPtr.Zero);
                n++;
            }
            return true;
        }, IntPtr.Zero);
        // „TaskbarCreated“: Programme melden ihre Tray-Symbole erneut (die erste Meldung wurde blockiert)
        SendNotifyMessage(new IntPtr(0xFFFF), RegisterWindowMessage("TaskbarCreated"), IntPtr.Zero, IntPtr.Zero);
        Log.Write($"Tray mit Adminrechten: Meldungen erlaubt ({n} Fenster), Programme neu angefragt");
    }

    public bool Running => _area != null && !_area.IsFailed;

    public void Start()
    {
        if (_area != null) return;
        try
        {
            // Läuft SplitDesk mit Adminrechten, blockiert Windows die Tray-Meldungen normaler Programme
            // (WM_COPYDATA von „unten nach oben“). Diese Meldungen ausdrücklich erlauben.
            bool elevated = Environment.IsPrivilegedProcess;
            if (elevated)
            {
                ChangeWindowMessageFilter(WM_COPYDATA, MSGFLT_ADD);
                ChangeWindowMessageFilter(WM_COPYGLOBALDATA, MSGFLT_ADD);
            }
            _area = new NotificationArea(NotificationArea.DEFAULT_PINNED, new TrayService(), new ExplorerTrayService());
            _area.Initialize();
            // Abzeichen (z. B. Discord) und Fortschritt (Downloads) empfangen – muss bereit sein, BEVOR die
            // Programme gleich neu angefragt werden
            Badges.Attach();
            if (elevated) AllowTrayMessages();
            if (_area.IsFailed)
            {
                Stop();
                return;
            }
            _area.TrayIcons.CollectionChanged += OnCollectionChanged;
            foreach (var icon in _area.TrayIcons) Subscribe(icon);
            Changed?.Invoke();
        }
        catch
        {
            Stop();
        }
    }

    public void Stop()
    {
        Badges.Detach();
        var area = _area;
        _area = null;
        if (area != null)
        {
            try { area.TrayIcons.CollectionChanged -= OnCollectionChanged; } catch { }
            try { area.Dispose(); } catch { }
        }
        foreach (var icon in _subscribed) icon.PropertyChanged -= OnIconChanged;
        _subscribed.Clear();
        foreach (var img in _images.Values) img?.Dispose();
        _images.Clear();
        _changedTimer?.Stop();
        Changed?.Invoke();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
            foreach (MsNotifyIcon icon in e.NewItems) Subscribe(icon);
        if (e.OldItems != null)
            foreach (MsNotifyIcon icon in e.OldItems) Forget(icon);
        Changed?.Invoke();
    }

    private void Subscribe(MsNotifyIcon icon)
    {
        if (_subscribed.Add(icon)) icon.PropertyChanged += OnIconChanged;
    }

    private void Forget(MsNotifyIcon icon)
    {
        if (_subscribed.Remove(icon)) icon.PropertyChanged -= OnIconChanged;
        if (_images.Remove(icon, out var img)) img?.Dispose();
    }

    private void OnIconChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Tooltip-Text und unsere eigene Positionsangabe ändern nichts an der Leiste
        if (e.PropertyName is nameof(MsNotifyIcon.Title) or nameof(MsNotifyIcon.Placement)) return;
        if (sender is MsNotifyIcon icon && e.PropertyName == nameof(MsNotifyIcon.Icon))
        {
            if (_images.Remove(icon, out var img)) img?.Dispose();
        }
        RaiseChangedSoon();
    }

    // Manche Programme (z. B. Sensor-Anzeigen, animierte Symbole) ändern ihr Symbol mehrmals pro Sekunde –
    // die Leisten dann gebündelt höchstens ~6× pro Sekunde neu zeichnen statt bei jeder Einzelmeldung.
    private System.Windows.Forms.Timer? _changedTimer;

    private void RaiseChangedSoon()
    {
        Perf.Count("Tray-Symbol geändert");
        if (_changedTimer == null)
        {
            _changedTimer = new System.Windows.Forms.Timer { Interval = 150 };
            _changedTimer.Tick += (_, _) =>
            {
                _changedTimer!.Stop();
                Perf.Run("Tray-Symbole zeichnen", () => Changed?.Invoke());
            };
        }
        if (!_changedTimer.Enabled) _changedTimer.Start();
    }

    private IEnumerable<MsNotifyIcon> Visible =>
        _area?.TrayIcons.Where(i => !i.IsHidden && (!IsOwn(i) || IsBattery(i))) ?? Enumerable.Empty<MsNotifyIcon>();

    /// <summary>Das eigene SplitDesk-Symbol hat einen festen Platz neben der Uhr.</summary>
    private static bool IsOwn(MsNotifyIcon i) =>
        !string.IsNullOrEmpty(i.Path) && string.Equals(i.Path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    // ---------------- Welche Symbole Windows direkt in der Leiste zeigt ----------------

    private List<string> _promoted = new();   // Exe-Namen (klein), in Windows-Reihenfolge
    private DateTime _promotedLoaded = DateTime.MinValue;

    /// <summary>
    /// Windows 11 merkt sich unter HKCU\Control Panel\NotifyIconSettings, welche Tray-Symbole
    /// in der Leiste angezeigt werden (IsPromoted) und in welcher Reihenfolge (UIOrderList).
    /// </summary>
    private List<string> Promoted()
    {
        if ((DateTime.UtcNow - _promotedLoaded).TotalSeconds < 10) return _promoted;
        _promotedLoaded = DateTime.UtcNow;
        var list = new List<string>();
        try
        {
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root != null)
            {
                var ids = new List<string>();
                if (root.GetValue("UIOrderList") is byte[] order)
                    for (int i = 0; i + 8 <= order.Length; i += 8)
                        ids.Add(BitConverter.ToUInt64(order, i).ToString());
                foreach (var name in root.GetSubKeyNames())
                    if (!ids.Contains(name)) ids.Add(name);

                foreach (var id in ids)
                {
                    using var k = root.OpenSubKey(id);
                    if (k?.GetValue("IsPromoted") is int promoted && promoted != 0
                        && k.GetValue("ExecutablePath") is string exe && exe.Length > 0)
                    {
                        var file = System.IO.Path.GetFileName(exe).ToLowerInvariant();
                        if (!list.Contains(file)) list.Add(file);
                    }
                }
            }
        }
        catch { }
        _promoted = list;
        return list;
    }

    private int PromotedIndex(MsNotifyIcon icon)
    {
        if (string.IsNullOrEmpty(icon.Path)) return -1;
        return Promoted().IndexOf(System.IO.Path.GetFileName(icon.Path).ToLowerInvariant());
    }

    /// <summary>
    /// Direkt in der Leiste: die Symbole, die du in Windows angeheftet hast.
    /// System-Symbole (Netzwerk, Lautstärke) zeichnet die Leiste selbst.
    /// </summary>
    public IReadOnlyList<MsNotifyIcon> Pinned => Traced(Visible
        .Where(i => !i.IsPinned)
        .Select(i => (icon: i, idx: IsBattery(i) ? int.MaxValue : PromotedIndex(i)))
        .Where(t => t.idx >= 0)
        .OrderBy(t => t.idx)
        .Select(t => t.icon)
        .ToList());

    private bool _traced;

    /// <summary>Für den Test: ist die Akkuanzeige wirklich in der Leiste angekommen?</summary>
    private IReadOnlyList<MsNotifyIcon> Traced(List<MsNotifyIcon> icons)
    {
        if (Program.TestMode && !_traced && icons.Any(IsBattery))
        {
            _traced = true;
            Log.Write("TEST Akku-Symbol in der Leiste");
        }
        return icons;
    }

    /// <summary>Hinter dem Pfeil: alle übrigen Programm-Symbole.</summary>
    public IReadOnlyList<MsNotifyIcon> Unpinned => Visible
        .Where(i => !i.IsPinned && PromotedIndex(i) < 0 && !IsBattery(i))
        .ToList();

    /// <summary>Unsere Akkuanzeige gehört immer direkt in die Leiste.</summary>
    internal static bool IsBattery(MsNotifyIcon icon) =>
        string.Equals(icon.Path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) && icon.Title?.Contains('%') == true;

    public Bitmap? Image(MsNotifyIcon icon)
    {
        if (_images.TryGetValue(icon, out var cached)) return cached;
        Bitmap? bmp = null;
        try
        {
            if (icon.Icon is System.Windows.Media.Imaging.BitmapSource src)
            {
                // Pixel direkt kopieren (statt über eine PNG-Datei im Speicher) – deutlich schneller
                var conv = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Pbgra32, null, 0);
                int w = conv.PixelWidth, h = conv.PixelHeight;
                if (w > 0 && h > 0 && w <= 512 && h <= 512)
                {
                    bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
                    try { conv.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, data.Stride * h, data.Stride); }
                    finally { bmp.UnlockBits(data); }
                }
            }
        }
        catch { bmp?.Dispose(); bmp = null; }
        _images[icon] = bmp;
        return bmp;
    }

    // ---------------- Maus an das Programm weiterreichen ----------------

    private static uint MouseParam()
    {
        var p = Cursor.Position;
        return (uint)((p.Y << 16) | (p.X & 0xFFFF));
    }

    private static System.Windows.Input.MouseButton ToWpf(MouseButtons b) => b switch
    {
        MouseButtons.Right => System.Windows.Input.MouseButton.Right,
        MouseButtons.Middle => System.Windows.Input.MouseButton.Middle,
        _ => System.Windows.Input.MouseButton.Left,
    };

    private static void Place(MsNotifyIcon icon, Rectangle screen) =>
        icon.Placement = new ManagedShell.Interop.NativeMethods.Rect(screen.Left, screen.Top, screen.Right, screen.Bottom);

    public void MouseDown(MsNotifyIcon icon, MouseButtons b, Rectangle screen)
    {
        try { Place(icon, screen); icon.IconMouseDown(ToWpf(b), MouseParam(), SystemInformation.DoubleClickTime); } catch { }
    }

    public void MouseUp(MsNotifyIcon icon, MouseButtons b, Rectangle screen)
    {
        try { Place(icon, screen); icon.IconMouseUp(ToWpf(b), MouseParam(), SystemInformation.DoubleClickTime); } catch { }
    }

    public void MouseEnter(MsNotifyIcon icon, Rectangle screen)
    {
        try { Place(icon, screen); icon.IconMouseEnter(MouseParam()); } catch { }
    }

    public void MouseLeave(MsNotifyIcon icon)
    {
        try { icon.IconMouseLeave(MouseParam()); } catch { }
    }

    public void MouseMove(MsNotifyIcon icon)
    {
        try { icon.IconMouseMove(MouseParam()); } catch { }
    }

    public void Dispose() => Stop();
}
