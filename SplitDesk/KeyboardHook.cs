using System.Runtime.InteropServices;

namespace SplitDesk;

/// <summary>
/// Systemweiter Tastatur-Hook für Win+Pfeiltasten und die Win-Taste. Läuft in einem eigenen Thread
/// mit eigener Nachrichtenschleife: Windows hält jeden Tastendruck an, bis der Hook geantwortet hat –
/// so verzögert eine beschäftigte Oberfläche nie die Tastatur (auch nicht im Spiel).
/// Die Rückrufe laufen deshalb NICHT auf dem UI-Thread und müssen schnell und threadsicher sein.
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
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int x, y;
        public uint lPrivate;
    }

    private const uint WM_QUIT = 0x0012;

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104, WM_KEYUP = 0x0101, WM_SYSKEYUP = 0x0105;
    private const uint LLKHF_INJECTED = 0x10;

    private readonly LowLevelProc _proc; // Referenz halten, sonst räumt der GC den Callback weg
    private IntPtr _hook;
    private readonly Thread _thread;
    private uint _threadId;

    /// <summary>
    /// Win+Pfeil (bzw. Win+Shift+Pfeil) gedrückt: (Taste, Shift). true = erledigt,
    /// die Taste wird nicht an Windows weitergegeben.
    /// </summary>
    public Func<Keys, bool, bool>? WinArrow { get; set; }

    /// <summary>Win-Taste allein gedrückt und losgelassen. true = erledigt (eigenes Startmenü), Windows öffnet seins nicht.</summary>
    public Func<bool>? WinAlone { get; set; }

    /// <summary>Win-Taste gerade heruntergedrückt (noch offen, ob allein oder als Kombination).</summary>
    public Action? WinDown { get; set; }

    private bool _winHeld, _winAlone;
    private uint _winTime; // letzter Win-Tastendruck

    public KeyboardHook()
    {
        _proc = Proc;
        var ready = new ManualResetEventSlim(false); // nicht entsorgen: der Thread setzt es evtl. erst nach dem Timeout
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero) Log.Write($"Tastatur-Hook fehlgeschlagen (Fehler {Marshal.GetLastWin32Error()})");
            ready.Set();
            // Nachrichtenschleife – ohne sie ruft Windows den Hook nie auf
            while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        })
        {
            IsBackground = true,
            Name = "SplitDesk-Tastatur",
            Priority = ThreadPriority.AboveNormal, // Tastendrücke nie warten lassen
        };
        _thread.Start();
        ready.Wait(2000);
    }

    private IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return Handle(nCode, wParam, lParam); }
        finally
        {
            Perf.Record("Tastatur-Hook", System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 5);
        }
    }

    private static bool Down(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    private IntPtr Handle(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            int msg = wParam.ToInt32();
            if (nCode >= 0 && WinAlone != null)
            {
                var kk = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                bool injected = (kk.flags & LLKHF_INJECTED) != 0;
                bool isWin = kk.vkCode is 0x5B or 0x5C;
                if (!injected || Program.TestMode)
                {
                    if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                    {
                        if (isWin)
                        {
                            // Das Loslassen kann verloren gehen (Win+L: Sperrbildschirm). Beim Halten wiederholt Windows
                            // die Taste mehrmals pro Sekunde – liegt mehr Zeit dazwischen, ist es ein neuer Druck.
                            if (!_winHeld || !Down((int)kk.vkCode) || unchecked(kk.time - _winTime) > 1500)
                            {
                                _winHeld = true;
                                _winAlone = true;
                                WinDown?.Invoke();
                            }
                            _winTime = kk.time;
                        }
                        else if (_winHeld) _winAlone = false; // Win+E usw. bleibt bei Windows
                    }
                    else if ((msg == WM_KEYUP || msg == WM_SYSKEYUP) && isWin)
                    {
                        bool alone = _winHeld && _winAlone;
                        _winHeld = _winAlone = false;
                        if (alone && WinAlone())
                        {
                            // Wie AutoHotkey: Maskentaste einspielen und Win selbst loslassen – dann denkt
                            // Windows an eine Tastenkombination und öffnet sein Startmenü nicht.
                            Native.keybd_event(0xE8, 0, 0, UIntPtr.Zero);
                            Native.keybd_event(0xE8, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
                            Native.keybd_event((byte)kk.vkCode, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
                            return new IntPtr(1);
                        }
                    }
                }
            }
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
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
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
