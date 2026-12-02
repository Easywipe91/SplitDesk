using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Systemweiter Tastatur-Hook für Win+Pfeiltasten. Läuft auf dem UI-Thread (braucht dessen
/// Nachrichtenschleife) und muss schnell zurückkehren – die eigentliche Arbeit wird nachgereicht.
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr extraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private const uint LLKHF_INJECTED = 0x10;

    private readonly LowLevelProc _proc; // Referenz halten, sonst räumt der GC den Callback weg
    private IntPtr _hook;

    /// <summary>
    /// Win+Pfeil (bzw. Win+Shift+Pfeil) gedrückt: (Taste, Shift). true = erledigt,
    /// die Taste wird nicht an Windows weitergegeben.
    /// </summary>
    public Func<Keys, bool, bool>? WinArrow { get; set; }

    public KeyboardHook()
    {
        _proc = Proc;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) Log.Write($"Tastatur-Hook fehlgeschlagen (Fehler {Marshal.GetLastWin32Error()})");
    }

    private static bool Down(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    private IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            int msg = wParam.ToInt32();
            if (nCode >= 0 && (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && WinArrow != null)
            {
                var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                var key = (Keys)k.vkCode;
                bool arrow = key is Keys.Left or Keys.Right or Keys.Up or Keys.Down;
                bool win = Down(0x5B) || Down(0x5C);
                // Win+Pfeil und Win+Shift+Pfeil – mit Strg/Alt bleibt es bei Windows
                bool shift = Down(0x10);
                bool other = Down(0x11) || Down(0x12);
                // Auch eingespielte Tasten zulassen (Fernsteuerung, Makro-Tastaturen) – SplitDesk selbst
                // spielt nie Pfeiltasten ein, eine Schleife ist also ausgeschlossen.
                if (arrow && win && !other && WinArrow(key, shift))
                    return new IntPtr(1);
            }
        }
        catch (Exception ex)
        {
            Log.Write("Tastatur-Hook: " + ex.Message);
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}

/// <summary>Halbdurchsichtige Vorschau der Ziel-Hälfte beim Ziehen eines Fensters (klickt durch).</summary>
internal sealed class SnapPreview : Form
{
    public SnapPreview()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Fx.AccentLight();
        Opacity = 0.28;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_LAYERED | WS_EX_TRANSPARENT (klickt durch) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            cp.ExStyle |= 0x80000 | 0x20 | 0x08000000 | (int)Native.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Fx.DarkRounded(Handle, true);
    }

    /// <summary>Über <paramref name="zone"/> anzeigen, direkt unter dem gezogenen Fenster.</summary>
    public void ShowAt(Rectangle zone, IntPtr below)
    {
        var r = Rectangle.Inflate(zone, -8, -8);
        if (!IsHandleCreated) CreateHandle();
        Native.SetWindowPos(Handle, below == IntPtr.Zero ? Native.HWND_TOPMOST : below, r.X, r.Y, r.Width, r.Height,
            Native.SWP_NOACTIVATE | 0x0040 /* SWP_SHOWWINDOW */);
        if (!Visible) Visible = true;
    }

    public void HideNow()
    {
        if (Visible) Visible = false;
    }
}
