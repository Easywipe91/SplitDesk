using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace SplitDesk;

/// <summary>
/// Windows-Mitteilungen lesen (wie es Smartwatch-Apps tun). Die Knöpfe einer Mitteilung können
/// nicht ausgelöst werden – ein Klick öffnet nur die App.
/// </summary>
internal static class Notes
{
    public sealed record Note(uint Id, string App, string Aumid, string Title, string Body, DateTimeOffset Time, Bitmap? Icon);

    private static readonly Dictionary<string, Bitmap?> IconCache = new();
    private static bool _busy, _broken;

    /// <summary>Anzahl beim letzten Abruf (für die Zahl neben der Uhr).</summary>
    public static int Count { get; private set; }
    public static event Action? CountChanged;

    private static UserNotificationListener? Listener()
    {
        if (_broken) return null;
        try { return UserNotificationListener.Current; }
        catch (Exception ex)
        {
            _broken = true;
            Log.Write("Mitteilungen nicht verfügbar: " + ex.Message);
            return null;
        }
    }

    /// <summary>Zugriff prüfen und – nur auf Klick des Nutzers – einmalig anfragen.</summary>
    public static async Task<bool> EnsureAccessAsync(bool ask)
    {
        var l = Listener();
        if (l == null) return false;
        try
        {
            var status = l.GetAccessStatus();
            if (status == UserNotificationListenerAccessStatus.Unspecified && ask)
                status = await l.RequestAccessAsync();
            return status == UserNotificationListenerAccessStatus.Allowed;
        }
        catch (Exception ex)
        {
            Log.Write("Mitteilungen – Zugriff: " + ex.Message);
            return false;
        }
    }

    public static async Task<List<Note>> GetAsync()
    {
        var list = new List<Note>();
        var l = Listener();
        if (l == null || !await EnsureAccessAsync(false)) return list;
        try
        {
            foreach (var n in await l.GetNotificationsAsync(NotificationKinds.Toast))
            {
                try
                {
                    string app = "", aumid = "";
                    Bitmap? icon = null;
                    try
                    {
                        app = n.AppInfo.DisplayInfo.DisplayName;
                        aumid = n.AppInfo.AppUserModelId ?? "";
                        icon = await IconAsync(n);
                    }
                    catch { }

                    var texts = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric)?
                        .GetTextElements().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList()
                        ?? new List<string>();
                    string title = texts.FirstOrDefault() ?? app;
                    string body = string.Join(" ", texts.Skip(1));
                    list.Add(new Note(n.Id, app, aumid, title, body, n.CreationTime, icon));
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Write("Mitteilungen lesen: " + ex.Message);
        }
        list.Sort((a, b) => b.Time.CompareTo(a.Time));
        SetCount(list.Count);
        return list;
    }

    /// <summary>Nur die Anzahl aktualisieren (läuft regelmäßig, ohne Bilder, im Hintergrund).</summary>
    public static async Task RefreshCountAsync()
    {
        if (_busy || _broken) return;
        _busy = true;
        try
        {
            // Abfrage im Hintergrund – Windows' Mitteilungsdienst antwortet nicht immer sofort
            int n = await Task.Run(async () =>
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    var l = Listener();
                    if (l == null || l.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed) return -1;
                    return (await l.GetNotificationsAsync(NotificationKinds.Toast)).Count;
                }
                catch { return -1; }
                finally
                {
                    Perf.Record("Mitteilungen zählen (Hintergrund)", System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 500);
                }
            });
            if (n >= 0) SetCount(n);
        }
        finally { _busy = false; }
    }

    private static void SetCount(int n)
    {
        if (n == Count) return;
        Count = n;
        CountChanged?.Invoke();
    }

    public static void Remove(uint id)
    {
        try { Listener()?.RemoveNotification(id); SetCount(Math.Max(0, Count - 1)); } catch { }
    }

    /// <summary>
    /// Alle löschen: einzeln entfernen – ClearNotifications() wirkt bei Programmen ohne Paket-Kennung nicht
    /// zuverlässig, die Mitteilungen kamen sonst nach einer Sekunde zurück.
    /// </summary>
    public static async Task ClearAsync(IEnumerable<uint> ids)
    {
        var l = Listener();
        if (l == null) return;
        var all = new HashSet<uint>(ids);
        try
        {
            foreach (var n in await l.GetNotificationsAsync(NotificationKinds.Toast)) all.Add(n.Id);
        }
        catch { }
        int failed = 0;
        foreach (var id in all)
        {
            try { l.RemoveNotification(id); }
            catch { failed++; }
        }
        if (failed > 0) Log.Write($"Mitteilungen löschen: {failed} von {all.Count} fehlgeschlagen");
        SetCount(0);
    }

    /// <summary>App der Mitteilung öffnen.</summary>
    public static void OpenApp(Note note)
    {
        if (note.Aumid.Length == 0) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", "shell:AppsFolder\\" + note.Aumid) { UseShellExecute = true });
        }
        catch { }
    }

    private static async Task<Bitmap?> IconAsync(UserNotification n)
    {
        var key = n.AppInfo.AppUserModelId ?? n.AppInfo.DisplayInfo.DisplayName;
        if (IconCache.TryGetValue(key, out var cached)) return cached;
        Bitmap? bmp = null;
        try
        {
            var logo = n.AppInfo.DisplayInfo.GetLogo(new Windows.Foundation.Size(32, 32));
            using var stream = await logo.OpenReadAsync();
            using var s = stream.AsStreamForRead();
            using var img = Image.FromStream(s);
            bmp = new Bitmap(img, 32, 32);
        }
        catch { }
        IconCache[key] = bmp;
        return bmp;
    }
}
