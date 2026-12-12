using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SplitDesk;

/// <summary>Aktuelle Netzwerkverbindung (für das Flyout über der Leiste).</summary>
internal static class Net
{
    public sealed record Info(string Name, bool Wlan, bool Internet, long SpeedBps, string Ip, string NicId);

    public static Info? Current()
    {
        try
        {
            string name = "", nicId = "";
            bool wlan = false, internet = false;
            try
            {
                var profile = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
                if (profile != null)
                {
                    name = profile.ProfileName ?? "";
                    wlan = profile.IsWlanConnectionProfile;
                    internet = profile.GetNetworkConnectivityLevel() ==
                               Windows.Networking.Connectivity.NetworkConnectivityLevel.InternetAccess;
                    nicId = profile.NetworkAdapter?.NetworkAdapterId.ToString("B") ?? "";
                }
            }
            catch { }

            var nics = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .ToList();
            var nic = nics.FirstOrDefault(n => n.Id.Equals(nicId, StringComparison.OrdinalIgnoreCase))
                      ?? nics.FirstOrDefault(n => n.GetIPProperties().GatewayAddresses.Any(g =>
                             g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)));
            if (nic == null) return name.Length > 0 ? new Info(name, wlan, internet, 0, "", "") : null;

            if (name.Length == 0) name = nic.Name;
            if (nicId.Length == 0) wlan = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            var ip = nic.GetIPProperties().UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
            return new Info(name, wlan, internet, nic.Speed, ip, nic.Id);
        }
        catch { return null; }
    }

    /// <summary>Empfangene/gesendete Bytes seit Start des Adapters.</summary>
    public static (long rx, long tx)? Bytes(string nicId)
    {
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == nicId);
            if (nic == null) return null;
            var st = nic.GetIPStatistics();
            return (st.BytesReceived, st.BytesSent);
        }
        catch { return null; }
    }

    public static string Speed(long bps) =>
        bps >= 1_000_000_000 ? $"{bps / 1_000_000_000.0:0.#} Gbit/s" :
        bps >= 1_000_000 ? $"{bps / 1_000_000} Mbit/s" : bps > 0 ? $"{bps / 1000} kbit/s" : "";

    public static string Rate(double bytesPerSec) =>
        bytesPerSec >= 1_000_000 ? $"{bytesPerSec / 1_000_000:0.0} MB/s" :
        bytesPerSec >= 1_000 ? $"{bytesPerSec / 1_000:0} KB/s" : $"{bytesPerSec:0} B/s";

    // ---------------- Netzlaufwerke ----------------

    public sealed record Drive(string Letter, string Name, string Remote);

    [System.Runtime.InteropServices.DllImport("mpr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int WNetGetConnection(string local, System.Text.StringBuilder remote, ref int length);

    /// <summary>
    /// Verbundene Netzlaufwerke. Liest zuerst die Registry (HKCU\Network) – die sieht SplitDesk auch mit
    /// Adminrechten, wo Windows die Laufwerke des normalen Benutzers sonst ausblendet.
    /// </summary>
    public static List<Drive> MappedDrives()
    {
        var map = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var net = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Network");
            if (net != null)
                foreach (var letter in net.GetSubKeyNames())
                {
                    using var k = net.OpenSubKey(letter);
                    if (k?.GetValue("RemotePath") is string remote && letter.Length == 1) map[letter.ToUpperInvariant()] = remote;
                }
        }
        catch { }
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Network) continue;
                var letter = d.Name[..1].ToUpperInvariant();
                if (map.ContainsKey(letter)) continue;
                var sb = new System.Text.StringBuilder(512);
                int len = sb.Capacity;
                map[letter] = WNetGetConnection(letter + ":", sb, ref len) == 0 ? sb.ToString() : "";
            }
        }
        catch { }
        return map.Select(kv =>
        {
            var parts = kv.Value.Trim('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var name = parts.Length >= 2 ? $"{parts[^1]} ({parts[0]})" : kv.Value;
            return new Drive(kv.Key, name.Length > 0 ? name : L.T("Netzlaufwerk", "Network drive"), kv.Value);
        }).ToList();
    }
}
