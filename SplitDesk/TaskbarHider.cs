using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>Blendet die Windows-Taskleiste aus und stellt sie beim Beenden wieder her.</summary>
internal sealed class TaskbarHider
{
    private bool _active;
    private bool _tempShown;
    private DateTime _tempShownAt;
    private DateTime _lastOverTaskbar;
    private bool? _originalAutoHide;
    private Native.RECT? _originalWorkArea;
    private Rectangle _monitor;

    public bool IsActive => _active;
    public bool TemporarilyShown => _tempShown;

    /// <summary>Taskleiste von Explorer (nicht das Tray-Fenster von SplitDesk selbst).</summary>
    private static IntPtr ExplorerTray()
    {
        var h = IntPtr.Zero;
        while ((h = Native.FindWindowEx(IntPtr.Zero, h, "Shell_TrayWnd", null)) != IntPtr.Zero)
            if (!Win.IsOwnProcess(h)) return h;
        return IntPtr.Zero;
    }

    private static IEnumerable<IntPtr> TrayWindows()
    {
        var main = ExplorerTray();
        if (main != IntPtr.Zero) yield return main;
        var sec = IntPtr.Zero;
        while ((sec = Native.FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            yield return sec;
    }

    private static Native.APPBARDATA BarData() => new()
    {
        cbSize = Marshal.SizeOf<Native.APPBARDATA>(),
        hWnd = ExplorerTray(),
    };

    private static bool GetAutoHide()
    {
        var d = BarData();
        return (Native.SHAppBarMessage(Native.ABM_GETSTATE, ref d).ToInt64() & Native.ABS_AUTOHIDE) != 0;
    }

    private static void SetAutoHide(bool on)
    {
        if (GetAutoHide() == on) return;
        var d = BarData();
        d.lParam = new IntPtr(on ? Native.ABS_AUTOHIDE : Native.ABS_ALWAYSONTOP);
        Native.SHAppBarMessage(Native.ABM_SETSTATE, ref d);
    }

    private static Native.RECT GetWorkArea()
    {
        var r = new Native.RECT();
        Native.SystemParametersInfo(Native.SPI_GETWORKAREA, 0, ref r, 0);
        return r;
    }

    private static void SetWorkArea(Native.RECT r) =>
        Native.SystemParametersInfo(Native.SPI_SETWORKAREA, 0, ref r, Native.SPIF_SENDCHANGE);

    public void Activate(Rectangle monitor)
    {
        if (!_active)
        {
            _originalAutoHide ??= GetAutoHide();
            _originalWorkArea ??= GetWorkArea();
        }
        _active = true;
        _tempShown = false;
        _monitor = monitor;

        SetAutoHide(true);
        foreach (var w in TrayWindows()) Native.ShowWindow(w, Native.SW_HIDE);
        SetWorkArea(Native.RECT.From(monitor));
    }

    /// <summary>Regelmäßig aufrufen: Windows blendet die Leiste gern selbst wieder ein.</summary>
    public void Enforce()
    {
        if (!_active) return;

        if (_tempShown)
        {
            AutoHideAfterTrayUse();
            return;
        }

        foreach (var w in TrayWindows())
            if (Native.IsWindowVisible(w)) Native.ShowWindow(w, Native.SW_HIDE);

        if (GetWorkArea().ToRectangle() != _monitor)
            SetWorkArea(Native.RECT.From(_monitor));
    }

    /// <summary>Windows-Taskleiste kurz zeigen (für Tray-Symbole).</summary>
    public void SetTemporarilyShown(bool show)
    {
        if (!_active) return;
        if (show)
        {
            SetAutoHide(_originalAutoHide ?? false);
            foreach (var w in TrayWindows()) Native.ShowWindow(w, Native.SW_SHOW);
            _tempShown = true;
            _tempShownAt = DateTime.UtcNow;
            _lastOverTaskbar = DateTime.UtcNow;
        }
        else
        {
            Activate(_monitor);
        }
    }

    private void AutoHideAfterTrayUse()
    {
        var now = DateTime.UtcNow;
        if ((now - _tempShownAt).TotalSeconds < 4) return;

        Native.GetCursorPos(out var p);
        var fgClass = Win.ClassName(Native.GetForegroundWindow());
        bool trayRelated = fgClass is "Shell_TrayWnd" or "NotifyIconOverflowWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "Xaml_WindowedPopupClass";

        bool over = TrayWindows().Any(w => Win.Rect(w).Contains(p.X, p.Y));
        if (over || trayRelated) _lastOverTaskbar = now;

        if ((now - _lastOverTaskbar).TotalSeconds > 3)
            SetTemporarilyShown(false);
    }

    public void Restore()
    {
        if (!_active) return;
        _active = false;
        _tempShown = false;
        SetAutoHide(_originalAutoHide ?? false);
        foreach (var w in TrayWindows()) Native.ShowWindow(w, Native.SW_SHOW);
        if (_originalWorkArea is { } wa) SetWorkArea(wa);
    }

    /// <summary>Notfall: "SplitDesk.exe --restore"</summary>
    public static void EmergencyRestore()
    {
        SetAutoHide(false);
        foreach (var w in TrayWindows()) Native.ShowWindow(w, Native.SW_SHOW);
    }
}
