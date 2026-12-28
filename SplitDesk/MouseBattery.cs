using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace SplitDesk;

/// <summary>
/// Akkustand einer kabellosen Razer-Maus. Die eigene Taskleiste zeichnet ihn selbst (<see cref="Shown"/>), nur bei der
/// Windows-Taskleiste gibt es ein Tray-Symbol. Die Naga Pro wird direkt gefragt
/// (<see cref="MouseHid"/>), dazu und für andere Mäuse zählt das Protokoll von Razer Synapse 4.
/// </summary>
internal sealed class MouseBattery : IDisposable
{
    public const int Off = 0, Symbol = 1, SymbolWithNumber = 2;

    public sealed record State(string Name, int Level, bool Charging, bool Remembered = false);

    private readonly Func<AppConfig> _cfg;
    private readonly Action _openSettings;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 30_000 };
    private readonly SynchronizationContext _ui;
    private NotifyIcon? _tray;
    private Icon? _icon;
    private State? _state;
    // je Protokolldatei: gelesene Länge und letzter Eintrag darin (nur im Hintergrund benutzt)
    private readonly Dictionary<string, (long Length, (string Time, State State)? Entry)> _files = new();
    private bool _busy, _disposed;

    // Nach dem Start braucht Synapse manchmal Minuten, bis es die Maus erreicht: so lange gilt der letzte Stand
    private static readonly TimeSpan RememberFor = TimeSpan.FromMinutes(15);
    private readonly DateTime _start = DateTime.Now;
    private bool _live; // seit dem Start hat Synapse einen Wert geliefert

    // Direkte Abfrage: selten, damit Synapse und der Akku der Maus nichts davon merken (nur im Hintergrund benutzt)
    private static readonly TimeSpan AskAgain = TimeSpan.FromMinutes(10);
    private (DateTime Time, State State)? _latest; // neuester Stand seit dem Start
    private bool _answered;
    private string _channels = "";
    private const int Waiting = 10_000, Normal = 30_000;

    private static string RememberFile => Path.Combine(AppConfig.Dir, "battery.json");
    private State? _remembered = LoadRemembered();

    public MouseBattery(Func<AppConfig> cfg, Action openSettings)
    {
        _cfg = cfg;
        _openSettings = openSettings;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _timer.Tick += (_, _) => Refresh();
        Apply();
    }

    /// <summary>Nach einer Änderung der Einstellungen.</summary>
    public void Apply()
    {
        if (_cfg().MouseBatteryStyle == Off)
        {
            _timer.Stop();
            _state = null;
            Hide();
            return;
        }
        _timer.Start();
        Show();
        Refresh();
    }

    private static string LogDir =>
        Program.TestMode && Environment.GetEnvironmentVariable("SPLITDESK_SYNAPSE_DIR") is { Length: > 0 } test
            ? test
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Razer", "RazerAppEngine", "User Data", "Logs");

    private static bool SynapseRunning()
    {
        if (Program.TestMode) return true;
        var found = Process.GetProcessesByName("RazerAppEngine");
        foreach (var p in found) p.Dispose();
        return found.Length > 0;
    }

    private async void Refresh()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var (running, found, receiver, current) = await Task.Run(() =>
            {
                bool synapse = SynapseRunning();
                var entry = synapse ? ReadLatest() : null;
                var channels = MouseHid.Find();
                return (synapse, entry, channels.Count > 0, channels.Count > 0 ? AskMouse(channels, entry) : null);
            });
            _ui.Post(_ =>
            {
                if (_disposed || _cfg().MouseBatteryStyle == Off) return;
                var state = found?.State;
                if (receiver)
                {
                    // Schläft die Maus, bleibt der letzte Stand stehen, bis sie wieder antwortet
                    if (current != null) Remember(current);
                    _timer.Interval = current == null ? Waiting : Normal;
                    Set(current ?? _remembered ?? (state is { Level: >= 0 } ? state with { Charging = false, Remembered = true } : null), running);
                    return;
                }
                _timer.Interval = Normal;
                if (state is { Level: >= 0 })
                {
                    if (EntryTime(found!.Value.Time) >= _start) _live = true;
                    Remember(state);
                }
                // nichts Neues gefunden: letzten Stand behalten, solange Synapse läuft
                var next = running ? state ?? (_state is { Remembered: false } ? _state : null) : null;
                if (next is null or { Level: < 0 }) // Maus nicht (mehr) verbunden – oder kurz nach dem Start noch nicht gefunden
                    next = !_live && DateTime.Now - _start < RememberFor ? _remembered : null;
                Set(next, running);
            }, null);
        }
        catch (Exception ex)
        {
            Log.Write("Akkuanzeige: " + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private void Set(State? next, bool running)
    {
        if (next == _state) return;
        if (next == null) Log.Write("Akku: nicht mehr verfügbar – " + (running ? "Maus nicht verbunden" : "Synapse läuft nicht"));
        else Log.Write($"Akku: {next.Name} {next.Level} %{(next.Charging ? " (lädt)" : "")}{(next.Remembered ? " (letzter Stand)" : "")}");
        _state = next;
        Show();
    }

    private static DateTime EntryTime(string stamp) =>
        DateTime.TryParse(stamp.Trim('[', ']'), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : DateTime.MinValue;

    /// <summary>
    /// Neuester Stand seit dem Start, von der Maus selbst oder aus dem Synapse-Protokoll (null = noch keiner).
    /// Gefragt wird nur, wenn der Stand fehlt oder alt ist und der PC seitdem benutzt wurde.
    /// </summary>
    private State? AskMouse(List<string> channels, (string Time, State State)? synapse)
    {
        var best = _latest;
        if (synapse is { State.Level: >= 0 } s && EntryTime(s.Time) is var at && at >= _start && (best == null || at > best.Value.Time))
            best = _latest = (at, s.State);

        var key = string.Join("|", channels);
        bool replugged = key != _channels; // z. B. Ladekabel angesteckt
        var age = best == null ? TimeSpan.MaxValue : DateTime.Now - best.Value.Time;
        if (best == null || replugged || age > AskAgain && MouseHid.Idle() < age)
        {
            if (MouseHid.Read(channels) is { } answer)
            {
                if (!_answered) Log.Write("Akku: Maus antwortet direkt");
                _answered = true;
                best = _latest = (DateTime.Now, new State(MouseHid.Name, answer.Level, answer.Charging));
                _channels = key;
            }
        }
        return best?.State;
    }

    private static State? LoadRemembered()
    {
        try
        {
            return JsonSerializer.Deserialize<State>(File.ReadAllText(RememberFile)) is { Name: not null, Level: >= 0 and <= 100 } s
                ? s with { Charging = false, Remembered = true }
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Remember(State s)
    {
        var last = s with { Charging = false, Remembered = true };
        if (last == _remembered) return;
        _remembered = last;
        try { File.WriteAllText(RememberFile, JsonSerializer.Serialize(last)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Write("Akkustand nicht gespeichert: " + ex.Message); }
    }

    /// <summary>
    /// Synapse schreibt reihum in mehrere Dateien, und Windows zeigt deren Änderungszeit verspätet an.
    /// Darum zählt der Zeitstempel im Eintrag, nicht die Datei.
    /// </summary>
    private (string Time, State State)? ReadLatest()
    {
        if (!Directory.Exists(LogDir)) return null;
        (string Time, State State)? best = null;
        foreach (var path in Directory.GetFiles(LogDir, "systray_systrayv2*.log"))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!_files.TryGetValue(path, out var known) || known.Length != stream.Length)
                {
                    using var reader = new StreamReader(stream);
                    long length = stream.Length;
                    _files[path] = known = (length, Parse(reader.ReadToEnd()));
                }
                if (known.Entry is { } e && (best == null || string.CompareOrdinal(e.Time, best.Value.Time) > 0))
                    best = e;
            }
            catch (IOException)
            {
                // wird gerade ausgetauscht
            }
        }
        return best;
    }

    /// <summary>Neuester vollständiger Eintrag „connectingDeviceData“ mit Zeitstempel.</summary>
    internal static (string Time, State State)? Parse(string log)
    {
        const string marker = "connectingDeviceData: ";
        for (int at = log.LastIndexOf(marker, StringComparison.Ordinal); at >= 0;
             at = at == 0 ? -1 : log.LastIndexOf(marker, at - 1, StringComparison.Ordinal))
        {
            int line = log.LastIndexOf('\n', at) + 1, start = at + marker.Length, end = log.IndexOf('\n', start);
            var time = log[line..at];
            time = time[..(time.IndexOf(']') + 1)];
            try
            {
                using var json = JsonDocument.Parse(log[start..(end < 0 ? log.Length : end)].Trim());
                State? mouse = null, other = null;
                bool placeholder = false;
                foreach (var d in json.RootElement.EnumerateArray())
                {
                    if (!d.TryGetProperty("hasBattery", out var has) || has.ValueKind != JsonValueKind.True) continue;
                    var power = d.GetProperty("powerStatus");
                    var status = power.GetProperty("chargingStatus").GetString();
                    int level = Math.Clamp(power.GetProperty("level").GetInt32(), 0, 100);
                    // Beim Start meldet Synapse kurz „off, 0 %“, bevor es die Maus gefragt hat
                    if (status == "off" && level == 0) { placeholder = true; continue; }
                    var state = new State(d.GetProperty("name").GetProperty("en").GetString() ?? "Razer", level, status == "Charging");
                    if (state.Name.Contains("Naga", StringComparison.OrdinalIgnoreCase)
                        || d.TryGetProperty("category", out var c) && c.ToString().Equals("MOUSE", StringComparison.OrdinalIgnoreCase))
                        mouse ??= state;
                    else
                        other ??= state;
                }
                if ((mouse ?? other) is { } found) return (time, found);
                // Liste ohne Akku-Gerät: die Maus ist gerade nicht verbunden
                if (!placeholder) return (time, new State("", -1, false));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                // halb geschriebene oder anders aufgebaute Zeile: den Eintrag davor nehmen
            }
        }
        return null;
    }

    private void Show()
    {
        if (_state is not { } s)
        {
            Hide();
            return;
        }
        bool number = _cfg().MouseBatteryStyle == SymbolWithNumber;
        var text = $"{s.Name}: {s.Level} %" + (s.Charging ? L.T(" (lädt)", " (charging)") : "")
            + (s.Remembered ? L.T(" (letzter Stand)", " (last known)") : "");
        Shown = new Display(s.Level, s.Charging, number, text);
        // Eigene Leiste: kein Umweg über ein Tray-Symbol – das landete manchmal bei der versteckten Windows-Taskleiste
        if (_cfg().HideWindowsTaskbar)
        {
            RemoveTray();
            Changed?.Invoke();
            return;
        }
        if (_tray == null)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add(L.T("Einstellungen", "Settings"), null, (_, _) => _openSettings());
            _tray = new NotifyIcon { ContextMenuStrip = menu };
            _tray.DoubleClick += (_, _) => _openSettings();
        }
        var old = _icon;
        _icon = Draw(s, number, Math.Max(32, SystemInformation.SmallIconSize.Width));
        _tray.Icon = _icon;
        _tray.Text = text;
        _tray.Visible = true;
        old?.Dispose();
    }

    private void Hide()
    {
        bool was = Shown != null;
        Shown = null;
        RemoveTray();
        if (was) Changed?.Invoke();
    }

    private void RemoveTray()
    {
        _tray?.Dispose();
        _tray = null;
        _icon?.Dispose();
        _icon = null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public sealed record Display(int Level, bool Charging, bool Number, string Text);

    /// <summary>Was die eigene Taskleiste gerade zeigen soll (null = nichts).</summary>
    internal static Display? Shown { get; private set; }

    /// <summary><see cref="Shown"/> hat sich geändert (UI-Thread).</summary>
    internal static event Action? Changed;

    /// <summary>Quadratisches Symbol für die Windows-Taskleiste.</summary>
    private static Icon Draw(State s, bool number, int size)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            // mit Zahl höher, damit die Ziffern auch im kleinen Quadrat lesbar bleiben
            float h = size * (number ? 0.78f : 0.56f);
            BatteryArt.Draw(g, new RectangleF(0, (size - h) / 2, size, h), s.Level, s.Charging, number, percentSign: false);
        }
        var handle = bmp.GetHicon();
        try { using var tmp = Icon.FromHandle(handle); return (Icon)tmp.Clone(); }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        Hide();
    }
}
