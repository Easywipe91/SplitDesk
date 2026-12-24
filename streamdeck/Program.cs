using System.Diagnostics;
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SplitDeskDeck;

/// <summary>
/// Wird von der Stream-Deck-Software gestartet (-port, -pluginUUID, -registerEvent, -info) und spricht mit ihr über einen
/// lokalen WebSocket. Tastendrücke gehen über eine Named Pipe an das laufende SplitDesk, von dort kommt der aktuelle Stand.
/// </summary>
internal static class Program
{
    private const string Action = "com.easywipe91.splitdesk.scene";

    private sealed class Key
    {
        public string Scene = "";
        public string ShownImage = "", ShownTitle = "\0";
    }

    private static readonly ClientWebSocket Ws = new();
    private static readonly SemaphoreSlim SendLock = new(1, 1);
    private static readonly CancellationTokenSource Stop = new();
    private static readonly Dictionary<string, Key> Keys = new(); // context → Taste
    private static readonly object Gate = new();
    private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SplitDesk");

    private static JsonNode? _state;              // letzter Stand von SplitDesk
    private static StreamWriter? _pipe;           // null = SplitDesk läuft nicht
    private static string? _inspector;            // offene Tasteneinstellungen (context der Taste)

    private static async Task<int> Main(string[] args)
    {
        string Arg(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : "";
        if (!int.TryParse(Arg("-port"), out int port) || Arg("-pluginUUID").Length == 0 || Arg("-registerEvent").Length == 0) return 1;
        try { File.Delete(Path.Combine(DataDir, "streamdeck.log")); } catch { }
        Write("Start");
        try
        {
            await Ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), Stop.Token);
            await Send(new JsonObject { ["event"] = Arg("-registerEvent"), ["uuid"] = Arg("-pluginUUID") });
            var receive = Receive();
            _ = Task.Run(TalkToSplitDesk);
            await Task.WhenAny(receive, WatchForUpdate());
        }
        catch (Exception ex) { Write("Fehler: " + ex.Message); return 1; }
        Stop.Cancel();
        Write("Ende");
        return 0;
    }

    /// <summary>SplitDesk ersetzt diese .exe bei einem Update – dann beenden, Stream Deck startet die neue.</summary>
    private static async Task WatchForUpdate()
    {
        var self = Environment.ProcessPath!;
        var time = File.GetLastWriteTimeUtc(self);
        while (true)
        {
            await Task.Delay(2000, Stop.Token);
            if (File.Exists(self) && File.GetLastWriteTimeUtc(self) != time)
            {
                await Task.Delay(1000);
                Write("Neue Version vorhanden");
                return;
            }
        }
    }

    // ---------------- Stream Deck ----------------

    private static async Task Send(JsonObject msg)
    {
        var data = Encoding.UTF8.GetBytes(msg.ToJsonString());
        await SendLock.WaitAsync(Stop.Token);
        try { await Ws.SendAsync(data, WebSocketMessageType.Text, true, Stop.Token); }
        finally { SendLock.Release(); }
    }

    private static async Task Receive()
    {
        var buf = new byte[32 * 1024];
        using var ms = new MemoryStream();
        while (Ws.State == WebSocketState.Open)
        {
            WebSocketReceiveResult r;
            try { r = await Ws.ReceiveAsync(buf, Stop.Token); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { return; }
            if (r.MessageType == WebSocketMessageType.Close) return;
            ms.Write(buf, 0, r.Count);
            if (!r.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            ms.SetLength(0);
            try { await OnEvent(JsonNode.Parse(text)); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { Write("Nachricht: " + ex.Message); }
        }
    }

    private static async Task OnEvent(JsonNode? e)
    {
        if ((string?)e?["action"] is { } action && action != Action) return;
        var context = (string?)e?["context"] ?? "";
        switch ((string?)e?["event"])
        {
            case "willAppear":
            case "didReceiveSettings":
                lock (Gate)
                {
                    if (!Keys.TryGetValue(context, out var k)) Keys[context] = k = new Key();
                    k.Scene = (string?)e!["payload"]?["settings"]?["scene"] ?? "";
                    k.ShownImage = "";
                    k.ShownTitle = "\0";
                }
                await Refresh();
                break;
            case "willDisappear":
                lock (Gate) Keys.Remove(context);
                break;
            case "keyDown":
                _ = Task.Run(() => Press(context, (string?)e!["payload"]?["settings"]?["scene"] ?? ""));
                break;
            case "propertyInspectorDidAppear":
                _inspector = context;
                await SendToInspector();
                break;
            case "propertyInspectorDidDisappear":
                if (_inspector == context) _inspector = null;
                break;
            case "sendToPlugin": // Tasteneinstellungen fragen nach den Szenen
                _inspector = context;
                await SendToInspector();
                break;
        }
    }

    private static async Task Press(string context, string scene)
    {
        try
        {
            if (scene.Length == 0) { await Notify("showAlert", context); return; }
            if (_pipe == null)
            {
                StartSplitDesk();
                for (int i = 0; i < 100 && _pipe == null; i++) await Task.Delay(200, Stop.Token);
            }
            if (_pipe is not { } pipe || Scene(scene) == null) { await Notify("showAlert", context); return; }
            await pipe.WriteLineAsync(new JsonObject { ["cmd"] = "apply", ["scene"] = scene }.ToJsonString());
        }
        catch (Exception ex)
        {
            Write("Taste: " + ex.Message);
            try { await Notify("showAlert", context); } catch { }
        }
    }

    private static Task Notify(string ev, string context) => Send(new JsonObject { ["event"] = ev, ["context"] = context });

    private static JsonNode? Scene(string id) =>
        (_state?["scenes"] as JsonArray)?.FirstOrDefault(s => (string?)s?["id"] == id);

    /// <summary>Bild und Titel aller Tasten anpassen (nur, was sich geändert hat).</summary>
    private static async Task Refresh()
    {
        List<(string context, Key key)> keys;
        lock (Gate) keys = Keys.Select(k => (k.Key, k.Value)).ToList();
        foreach (var (context, key) in keys)
        {
            var scene = key.Scene.Length > 0 ? Scene(key.Scene) : null;
            // SplitDesk (noch) nicht erreichbar: eine schon gezeichnete Taste so lassen
            if (_state == null && key.ShownImage.Length > 0) continue;
            var areas = (scene?["areas"] as JsonArray)?.Select(a => a is JsonArray n ? n.Select(v => (double)v!).ToArray() : Array.Empty<double>()).ToList();
            bool running = scene != null && (string?)_state?["running"] == key.Scene;
            bool active = _pipe != null && scene != null && (string?)_state?["active"] == key.Scene;
            var image = KeyImage.DataUri(KeyImage.Svg(areas ?? (key.Scene.Length == 0 || _state == null ? new List<double[]>() : null), active, running ? (int?)_state?["percent"] ?? 0 : -1));
            var title = scene != null ? KeyImage.Title((string?)scene["name"] ?? "") : "";
            if (image != key.ShownImage)
            {
                key.ShownImage = image;
                await Send(new JsonObject { ["event"] = "setImage", ["context"] = context, ["payload"] = new JsonObject { ["image"] = image, ["target"] = 0 } });
            }
            if (title != key.ShownTitle)
            {
                key.ShownTitle = title;
                await Send(new JsonObject { ["event"] = "setTitle", ["context"] = context, ["payload"] = new JsonObject { ["title"] = title, ["target"] = 0 } });
            }
        }
    }

    private static async Task SendToInspector()
    {
        if (_inspector is not { } context) return;
        var scenes = new JsonArray((_state?["scenes"] as JsonArray ?? new JsonArray())
            .Select(s => (JsonNode)new JsonObject { ["id"] = (string?)s?["id"], ["name"] = (string?)s?["name"] }).ToArray());
        await Send(new JsonObject
        {
            ["event"] = "sendToPropertyInspector", ["action"] = Action, ["context"] = context,
            ["payload"] = new JsonObject { ["connected"] = _pipe != null, ["scenes"] = scenes },
        });
    }

    // ---------------- SplitDesk ----------------

    private static async Task TalkToSplitDesk()
    {
        var name = "SplitDesk.Scenes." + Process.GetCurrentProcess().SessionId;
        while (!Stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2000, Stop.Token);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                while (await reader.ReadLineAsync(Stop.Token) is { } line)
                {
                    _state = JsonNode.Parse(line);
                    if (_pipe == null) Write("Verbunden mit SplitDesk " + (string?)_state?["version"]);
                    _pipe = writer;
                    await Refresh();
                    await SendToInspector();
                }
            }
            catch (OperationCanceledException) when (Stop.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or JsonException
                                           or WebSocketException or InvalidOperationException or ObjectDisposedException)
            {
                if (ex is not TimeoutException) Write("SplitDesk: " + ex.Message);
            }
            if (_pipe != null)
            {
                _pipe = null;
                Write("Verbindung zu SplitDesk beendet");
                try { await Refresh(); await SendToInspector(); } catch { }
            }
            try { await Task.Delay(1500, Stop.Token); } catch { return; }
        }
    }

    private static void StartSplitDesk()
    {
        try
        {
            var file = Path.Combine(DataDir, "exe.txt");
            var exe = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
            if (!exe.EndsWith("SplitDesk.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe)) { Write("SplitDesk nicht gefunden"); return; }
            Write("Starte SplitDesk");
            Process.Start(new ProcessStartInfo(exe, "--background") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
        }
        catch (Exception ex) { Write("SplitDesk starten: " + ex.Message); }
    }

    private static void Write(string text)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            lock (Gate) File.AppendAllText(Path.Combine(DataDir, "streamdeck.log"), $"{DateTime.Now:HH:mm:ss} {text}\n");
        }
        catch { }
    }
}
