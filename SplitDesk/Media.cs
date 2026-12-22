using Windows.Media.Control;

namespace SplitDesk;

/// <summary>Was gerade läuft (Spotify, Browser, VLC …) – über die Medien-Steuerung von Windows.</summary>
internal static class Media
{
    public sealed record Info(string Title, string Artist, string App, bool Playing, Bitmap? Cover, bool CanPrev, bool CanNext);

    private static GlobalSystemMediaTransportControlsSessionManager? _mgr;
    private static string _coverKey = "";
    private static Bitmap? _cover;

    private static async Task<GlobalSystemMediaTransportControlsSession?> Session()
    {
        try
        {
            _mgr ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            return _mgr.GetCurrentSession();
        }
        catch (Exception ex)
        {
            Log.Write("Medien: " + ex.Message);
            return null;
        }
    }

    public static async Task<Info?> GetAsync()
    {
        var s = await Session();
        if (s == null) return null;
        try
        {
            var props = await s.TryGetMediaPropertiesAsync();
            var pb = s.GetPlaybackInfo();
            if (props == null || string.IsNullOrWhiteSpace(props.Title)) return null;

            string key = props.Title + "|" + props.Artist + "|" + s.SourceAppUserModelId;
            if (key != _coverKey)
            {
                _coverKey = key;
                _cover = null; // nicht freigeben – ein offenes Flyout zeichnet das alte Cover evtl. noch
                try
                {
                    if (props.Thumbnail != null)
                    {
                        using var stream = await props.Thumbnail.OpenReadAsync();
                        using var st = stream.AsStreamForRead();
                        using var img = Image.FromStream(st);
                        _cover = new Bitmap(img, 96, 96);
                    }
                }
                catch { }
            }

            return new Info(props.Title, props.Artist ?? "", AppName(s.SourceAppUserModelId),
                pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                _cover,
                pb?.Controls?.IsPreviousEnabled ?? true,
                pb?.Controls?.IsNextEnabled ?? true);
        }
        catch (Exception ex)
        {
            Log.Write("Medien lesen: " + ex.Message);
            return null;
        }
    }

    private static string AppName(string? aumid)
    {
        if (string.IsNullOrEmpty(aumid)) return "";
        var n = aumid;
        int bang = n.IndexOf('!');
        if (bang > 0) n = n[(bang + 1)..]; // "Paket!App" → "App"
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        if (n.Equals("App", StringComparison.OrdinalIgnoreCase) && bang > 0) n = aumid[..bang].Split('.', '_')[^1];
        if (n.Length > 12 && n.All(char.IsLetterOrDigit) && n.Any(char.IsDigit)) return ""; // Kennung ohne lesbaren Namen
        return n.Length > 0 ? char.ToUpper(n[0]) + n[1..] : n;
    }

    public static async Task PlayPauseAsync()
    {
        try { if (await Session() is { } s) await s.TryTogglePlayPauseAsync(); } catch { }
    }

    public static async Task NextAsync()
    {
        try { if (await Session() is { } s) await s.TrySkipNextAsync(); } catch { }
    }

    public static async Task PreviousAsync()
    {
        try { if (await Session() is { } s) await s.TrySkipPreviousAsync(); } catch { }
    }
}
