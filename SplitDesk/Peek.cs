using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>Große Live-Vorschau eines Fensters an seiner echten Stelle, solange die Maus auf dem Vorschaubild bleibt.</summary>
internal sealed class PeekWindow : Form
{
    private IntPtr _thumb;

    public IntPtr Source { get; private set; }

    public PeekWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST) | 0x08000000; // WS_EX_NOACTIVATE
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Fx.DarkRounded(Handle, true);
    }

    /// <param name="below">Leiste, unter der die Vorschau liegen soll (Leiste und Vorschaubilder bleiben sichtbar)</param>
    public void ShowFor(IntPtr h, IntPtr below)
    {
        if (Source == h && Visible) return;
        Unregister();
        // Liegt es ohnehin vorne, gibt es nichts zu zeigen
        if (!Native.IsWindow(h) || h == Native.GetForegroundWindow() && !Native.IsIconic(h))
        {
            HideNow();
            return;
        }
        if (!IsHandleCreated) CreateHandle();
        if (Native.DwmRegisterThumbnail(Handle, h, out _thumb) != 0 || Native.DwmQueryThumbnailSourceSize(_thumb, out var src) != 0
            || src.cx < 50 || src.cy < 30)
        {
            HideNow();
            return;
        }

        Rectangle full, visible;
        if (Native.IsIconic(h))
        {
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            GetWindowPlacement(h, ref wp);
            full = Rectangle.FromLTRB(wp.normal.Left, wp.normal.Top, wp.normal.Right, wp.normal.Bottom);
            visible = full;
            if ((Win.Style(h) & Native.WS_THICKFRAME) != 0) // unsichtbarer Rand zum Anfassen
            {
                int b = SystemInformation.HorizontalResizeBorderThickness + SystemInformation.Border3DSize.Width + 2;
                visible = Rectangle.FromLTRB(full.Left + b, full.Top, full.Right - b, full.Bottom - b);
            }
        }
        else
        {
            full = Win.Rect(h);
            visible = Win.VisibleRect(h);
        }
        if (full.Width < 50 || full.Height < 30 || !SystemInformation.VirtualScreen.IntersectsWith(full))
        {
            HideNow();
            return;
        }

        var props = new Native.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = Native.DWM_TNP_RECTDESTINATION | Native.DWM_TNP_VISIBLE | Native.DWM_TNP_SOURCECLIENTAREAONLY,
            fVisible = true,
        };
        if (Math.Abs(src.cx - full.Width) <= 2 && Math.Abs(src.cy - full.Height) <= 2)
        {
            props.dwFlags |= 0x2; // DWM_TNP_RECTSOURCE: unsichtbaren Rand weglassen
            props.rcSource = Native.RECT.From(new Rectangle(visible.X - full.X, visible.Y - full.Y, visible.Width, visible.Height));
        }
        Bounds = visible;
        props.rcDestination = Native.RECT.From(new Rectangle(Point.Empty, visible.Size));
        Native.DwmUpdateThumbnailProperties(_thumb, ref props);
        Source = h;
        if (!Visible) Show();
        Native.SetWindowPos(Handle, below, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    public void HideNow()
    {
        Unregister();
        if (Visible) Hide();
    }

    private void Unregister()
    {
        if (_thumb != IntPtr.Zero) Native.DwmUnregisterThumbnail(_thumb);
        _thumb = IntPtr.Zero;
        Source = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public Point min, max;
        public Native.RECT normal;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
}
