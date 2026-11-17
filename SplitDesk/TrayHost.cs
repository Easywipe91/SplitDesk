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

    public bool Running => _area != null && !_area.IsFailed;

    public void Start()
    {
        if (_area != null) return;
        try
        {
            _area = new NotificationArea(NotificationArea.DEFAULT_PINNED, new TrayService(), new ExplorerTrayService());
            _area.Initialize();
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
        if (sender is MsNotifyIcon icon && e.PropertyName == nameof(MsNotifyIcon.Icon))
        {
            if (_images.Remove(icon, out var img)) img?.Dispose();
        }
        Changed?.Invoke();
    }

    private IEnumerable<MsNotifyIcon> Visible =>
        _area?.TrayIcons.Where(i => !i.IsHidden) ?? Enumerable.Empty<MsNotifyIcon>();

    /// <summary>Direkt in der Leiste (Netzwerk, Lautstärke … wie bei Windows).</summary>
    public IReadOnlyList<MsNotifyIcon> Pinned => Visible.Where(i => i.IsPinned).ToList();

    /// <summary>Hinter dem Pfeil.</summary>
    public IReadOnlyList<MsNotifyIcon> Unpinned => Visible.Where(i => !i.IsPinned).ToList();

    public Bitmap? Image(MsNotifyIcon icon)
    {
        if (_images.TryGetValue(icon, out var cached)) return cached;
        Bitmap? bmp = null;
        try
        {
            if (icon.Icon is System.Windows.Media.Imaging.BitmapSource src)
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
                using var ms = new MemoryStream();
                enc.Save(ms);
                ms.Position = 0;
                using var tmp = new Bitmap(ms);
                bmp = new Bitmap(tmp);
            }
        }
        catch { bmp = null; }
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
