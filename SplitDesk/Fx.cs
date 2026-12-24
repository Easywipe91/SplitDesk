using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Optik-Helfer: Acrylic/Transparenz, abgerundete Ecken, Windows-Einstellungen, Zeichenhilfen.</summary>
internal static class Fx
{
    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinCompAttrData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(IntPtr h, ref WinCompAttrData data);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_ENABLE_TRANSPARENTGRADIENT = 2;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    /// <summary>Hintergrund durchsichtig (optional mit Acrylic-Unschärfe) und eingefärbt.</summary>
    public static void Acrylic(IntPtr hwnd, bool blur, Color tint, int alpha)
    {
        alpha = Math.Clamp(alpha, blur ? 1 : 0, 255);
        var policy = new AccentPolicy
        {
            AccentState = blur ? ACCENT_ENABLE_ACRYLICBLURBEHIND : ACCENT_ENABLE_TRANSPARENTGRADIENT,
            AccentFlags = 2,
            GradientColor = unchecked((uint)((alpha << 24) | (tint.B << 16) | (tint.G << 8) | tint.R)),
        };
        int size = Marshal.SizeOf<AccentPolicy>();
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, p, false);
            var data = new WinCompAttrData { Attribute = WCA_ACCENT_POLICY, Data = p, SizeOfData = size };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>Dunkler Modus + abgerundete Ecken (Windows 11).</summary>
    /// <summary>
    /// Fenster ohne den dünnen Windows-11-Rahmen und ohne runde Ecken (sonst scheint dort der Desktop durch) –
    /// so sehen auch echte maximierte Fenster aus. false = wieder wie von Windows vorgesehen.
    /// </summary>
    public static bool PlainEdges(IntPtr hwnd, bool on)
    {
        int corner = on ? 1 : 0;             // DWMWCP_DONOTROUND / DEFAULT
        int border = on ? -2 : -1;           // DWMWA_COLOR_NONE / DEFAULT
        int a = DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));
        int b = DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int)); // DWMWA_BORDER_COLOR
        return a == 0 && b == 0;
    }

    public static void DarkRounded(IntPtr hwnd, bool rounded)
    {
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));        // DWMWA_USE_IMMERSIVE_DARK_MODE
        int corner = rounded ? 2 : 1;                                    // DWMWCP_ROUND / DONOTROUND
        DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));      // DWMWA_WINDOW_CORNER_PREFERENCE
    }

    // ---------------- Windows-Einstellungen ----------------

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SpiGetBool(uint action, uint param, out int value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SpiSetBool(uint action, uint param, IntPtr value, uint flags);

    private const uint SPI_GETWINARRANGING = 0x0082, SPI_SETWINARRANGING = 0x0083;

    /// <summary>Windows' eigenes Andocken (Einrasten beim Ziehen, Andock-Layouts, Snap Assist) an?</summary>
    public static bool WindowsSnapEnabled
    {
        get => !SpiGetBool(SPI_GETWINARRANGING, 0, out int v, 0) || v != 0;
        set => SpiSetBool(SPI_SETWINARRANGING, value ? 1u : 0u, IntPtr.Zero, 0x1 | 0x2 /* UPDATEINIFILE | SENDCHANGE */);
    }

    /// <summary>Taskleistensymbole mittig (Windows-11-Einstellung "Taskleistenausrichtung").</summary>
    public static bool TaskbarCentered()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return k?.GetValue("TaskbarAl") is not int v || v != 0;
        }
        catch { return true; }
    }

    /// <summary>Helle Akzentfarbe, wie Windows 11 sie im dunklen Modus für Markierungen nutzt.</summary>
    public static Color AccentLight()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (k?.GetValue("AccentPalette") is byte[] b && b.Length >= 8)
                return Color.FromArgb(b[4], b[5], b[6]);
        }
        catch { }
        return Color.FromArgb(76, 194, 255);
    }

    public static bool FontExists(string name) =>
        FontFamily.Families.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    // ---------------- Zeichnen ----------------

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRound(Graphics g, Color color, RectangleF r, float radius)
    {
        if (color.A == 0) return;
        using var b = new SolidBrush(color);
        using var p = RoundRect(r, radius);
        g.FillPath(b, p);
    }

    public static void DrawRound(Graphics g, Color color, RectangleF r, float radius, float width = 1f)
    {
        using var pen = new Pen(color, width);
        using var p = RoundRect(r, radius);
        g.DrawPath(pen, p);
    }

    public static readonly StringFormat Center = new()
    {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap,
    };

    public static readonly StringFormat LeftEllipsis = new()
    {
        Alignment = StringAlignment.Near,
        LineAlignment = StringAlignment.Center,
        Trimming = StringTrimming.EllipsisCharacter,
        FormatFlags = StringFormatFlags.NoWrap,
    };
}

/// <summary>Dunkles Kontextmenü im Windows-11-Stil.</summary>
internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Color.White : Color.FromArgb(140, 140, 140);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Color.White;
        base.OnRenderArrow(e);
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        private static readonly Color Back = Color.FromArgb(44, 44, 44);
        private static readonly Color Sel = Color.FromArgb(61, 61, 61);
        public override Color ToolStripDropDownBackground => Back;
        public override Color ImageMarginGradientBegin => Back;
        public override Color ImageMarginGradientMiddle => Back;
        public override Color ImageMarginGradientEnd => Back;
        public override Color MenuBorder => Color.FromArgb(70, 70, 70);
        public override Color MenuItemBorder => Sel;
        public override Color MenuItemSelected => Sel;
        public override Color MenuItemSelectedGradientBegin => Sel;
        public override Color MenuItemSelectedGradientEnd => Sel;
        public override Color MenuItemPressedGradientBegin => Sel;
        public override Color MenuItemPressedGradientEnd => Sel;
        public override Color SeparatorDark => Color.FromArgb(70, 70, 70);
        public override Color SeparatorLight => Back;
    }
}
