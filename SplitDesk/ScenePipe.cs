using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SplitDesk;

/// <summary>
/// Verbindung für das Stream-Deck-Plugin und die Befehlszeile (--scene): eine lokale Named Pipe, eine Zeile JSON je
/// Nachricht. Von außen lassen sich nur gespeicherte Szenen aufrufen oder die aktuelle Anordnung speichern.
/// </summary>
internal sealed class ScenePipe : IDisposable
{
    public static string PipeName => "SplitDesk.Scenes." + System.Diagnostics.Process.GetCurrentProcess().SessionId;

    private readonly CancellationTokenSource _stop = new();
    private readonly List<Client> _clients = new();
    private readonly Action<string, string> _command; // (Befehl, Szene) – kommt aus einem Hintergrund-Thread
    private volatile string _state = "{}";

    private sealed class Client(Stream stream)
    {
        private readonly SemaphoreSlim _one = new(1, 1);

        public async Task Send(string line, CancellationToken stop)
        {
            await _one.WaitAsync(stop);
            try
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), stop);
                await stream.FlushAsync(stop);
            }
            finally { _one.Release(); }
        }
    }

    public ScenePipe(Action<string, string> command)
    {
        _command = command;
        _ = Task.Run(Listen);
    }

    private static NamedPipeServerStream Create()
    {
        // Läuft SplitDesk mit Adminrechten, dürfte das normal gestartete Plugin sonst nicht zugreifen
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, sec);
    }

    private async Task Listen()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = Create();
                await pipe.WaitForConnectionAsync(_stop.Token);
                var mine = pipe;
                pipe = null;
                _ = Task.Run(() => Serve(mine));
            }
            catch (OperationCanceledException) { pipe?.Dispose(); return; }
            catch (Exception ex)
            {
                pipe?.Dispose();
                Log.WriteLimited("pipe", "Szenen-Verbindung: " + ex.Message);
                try { await Task.Delay(3000, _stop.Token); } catch { return; }
            }
        }
    }

    private async Task Serve(NamedPipeServerStream pipe)
    {
        var client = new Client(pipe);
        try
        {
            lock (_clients) _clients.Add(client);
            await client.Send(_state, _stop.Token);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (line.Length is 0 or > 4096) continue;
                try
                {
                    var msg = JsonNode.Parse(line);
                    _command((string?)msg?["cmd"] ?? "", (string?)msg?["scene"] ?? "");
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            lock (_clients) _clients.Remove(client);
            try { pipe.Dispose(); } catch { }
        }
    }

    /// <summary>Neuen Stand an alle Verbundenen schicken (nur, wenn sich etwas geändert hat).</summary>
    public void Publish(SceneManager scenes, IEnumerable<Scene> list)
    {
        var state = new JsonObject
        {
            ["type"] = "state",
            ["version"] = Updater.Current.ToString(3),
            ["active"] = scenes.ActiveId,
            ["running"] = scenes.RunningId,
            ["percent"] = scenes.Percent,
            ["scenes"] = new JsonArray(list.Select(s => (JsonNode)new JsonObject
            {
                ["id"] = s.Id,
                ["name"] = s.Name,
                ["areas"] = new JsonArray(s.Windows.Where(w => w.Area is { Length: 4 }).Take(8)
                    .Select(w => (JsonNode)new JsonArray(w.Area.Select(v => (JsonNode)JsonValue.Create(Math.Round(v, 3))).ToArray())).ToArray()),
            }).ToArray()),
        }.ToJsonString();
        if (state == _state) return;
        _state = state;
        Client[] all;
        lock (_clients) all = _clients.ToArray();
        foreach (var c in all)
            _ = Task.Run(async () => { try { await c.Send(state, _stop.Token); } catch { } });
    }

    /// <summary>Befehl an die laufende Instanz schicken (Aufruf mit --scene oder --save-scene).</summary>
    public static bool Send(string cmd, string scene)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(8000);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            reader.ReadLine(); // aktueller Stand
            pipe.Write(Encoding.UTF8.GetBytes(new JsonObject { ["cmd"] = cmd, ["scene"] = scene }.ToJsonString() + "\n"));
            pipe.Flush();
            pipe.WaitForPipeDrain();
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("Szene per Befehlszeile: " + ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_clients) _clients.Clear();
    }
}
