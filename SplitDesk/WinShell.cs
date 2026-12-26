using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;

namespace SplitDesk;

/// <summary>Shell-Funktionen: hochwertige Icons, App-IDs (Store-Apps), Verknüpfungen, Pins.</summary>
internal static class WinShell
{
    // ---------------- Icons über IShellItemImageFactory ----------------

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(Native.SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    private const int SIIGBF_BIGGERSIZEOK = 0x1;
    private const int SIIGBF_ICONONLY = 0x4;

    /// <summary>Icon für Datei, Verknüpfung, Exe oder "shell:AppsFolder\AUMID".</summary>
    public static Bitmap? ShellIcon(string parsingName, int size)
    {
        IShellItemImageFactory? factory = null;
        try
        {
            SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out factory);
            int hr = factory.GetImage(new Native.SIZE { cx = size, cy = size }, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out var hbm);
            if (hr != 0 || hbm == IntPtr.Zero)
            {
                Log.Write($"ShellIcon: GetImage 0x{hr:X8} für {parsingName}");
                return null;
            }
            try { return FromHBitmap(hbm, size); }
            finally { Native.DeleteObject(hbm); }
        }
        catch (Exception ex)
        {
            Log.Write($"ShellIcon: {ex.GetType().Name} {ex.Message} für {parsingName}");
            return null;
        }
        finally
        {
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr large, IntPtr small, uint count);

    /// <summary>
    /// Exe ohne eingebautes Icon (oder Verknüpfung darauf ohne eigenes Symbol): Windows zeigt dafür
    /// nur das leere Standard-Symbol.
    /// </summary>
    public static bool HasNoOwnIcon(string source)
    {
        if (source.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var (target, _) = ResolveLnk(source);
            if (target == null) return false;
            var icon = LnkIconPath(source);
            if (icon.Length > 0 && !icon.Equals(target, StringComparison.OrdinalIgnoreCase)) return false;
            source = target;
        }
        if (!source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        // Index -1: nur zählen. 0 = kein Icon drin bzw. Datei nicht lesbar (Xbox-Spieleordner)
        return ExtractIconEx(source, -1, IntPtr.Zero, IntPtr.Zero, 0) is 0 or uint.MaxValue;
    }

    private static string LnkIconPath(string lnk)
    {
        object? obj = null;
        try
        {
            obj = new CShellLink();
            ((IPersistFile)obj).Load(lnk, 0);
            var sb = new StringBuilder(1024);
            ((IShellLinkW)obj).GetIconLocation(sb, sb.Capacity, out _);
            return Environment.ExpandEnvironmentVariables(sb.ToString());
        }
        catch { return ""; }
        finally
        {
            if (obj != null) Marshal.ReleaseComObject(obj);
        }
    }

    // ---------------- Icons über SHGetFileInfo (Ersatzweg) ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>Icon einer Datei/Verknüpfung über SHGetFileInfo (32 px, ohne Verknüpfungspfeil).</summary>
    public static Bitmap? FileIcon(string path, int size)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new SHFILEINFO();
            const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0;
            if (SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON) == IntPtr.Zero
                || info.hIcon == IntPtr.Zero)
                return ExtractIcon(path, size);
            try
            {
                using var ico = Icon.FromHandle(info.hIcon);
                return Scale(ico, size);
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"FileIcon: {ex.Message} für {path}");
            return ExtractIcon(path, size);
        }
    }

    private static Bitmap? ExtractIcon(string path, int size)
    {
        try
        {
            using var ico = Icon.ExtractAssociatedIcon(path);
            return ico == null ? null : Scale(ico, size);
        }
        catch { return null; }
    }

    private static Bitmap Scale(Icon ico, int size)
    {
        using var bmp = ico.ToBitmap();
        var scaled = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(scaled);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(bmp, 0, 0, size, size);
        return scaled;
    }

    /// <summary>HBITMAP mit Alphakanal in eine Bitmap umwandeln (zeilenweise, auch bei "verkehrt herum" gespeicherten Bildern).</summary>
    private static Bitmap FromHBitmap(IntPtr hbm, int size)
    {
        using var bmp = Image.FromHbitmap(hbm);
        Bitmap result;
        if (Image.GetPixelFormatSize(bmp.PixelFormat) < 32)
        {
            result = new Bitmap(bmp);
        }
        else
        {
            int w = bmp.Width, h = bmp.Height;
            var rect = new Rectangle(0, 0, w, h);
            var src = bmp.LockBits(rect, ImageLockMode.ReadOnly, bmp.PixelFormat);
            var copy = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var dst = copy.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            bool hasAlpha = false;
            try
            {
                var row = new byte[w * 4];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(src.Scan0, y * src.Stride), row, 0, row.Length);
                    if (!hasAlpha)
                        for (int i = 3; i < row.Length; i += 4)
                            if (row[i] != 0) { hasAlpha = true; break; }
                    Marshal.Copy(row, 0, IntPtr.Add(dst.Scan0, y * dst.Stride), row.Length);
                }
            }
            finally
            {
                copy.UnlockBits(dst);
                bmp.UnlockBits(src);
            }

            if (hasAlpha)
            {
                result = new Bitmap(copy); // in normales ARGB umwandeln
                copy.Dispose();
            }
            else
            {
                copy.Dispose();
                result = new Bitmap(bmp); // Bild ohne Alpha: sonst wäre es unsichtbar
            }
        }

        if (result.Width == size && result.Height == size) return result;
        var scaled = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(result, 0, 0, size, size);
        }
        result.Dispose();
        return scaled;
    }

    /// <summary>Fenster-Icon über WM_GETICON / Klassen-Icon.</summary>
    public static Bitmap? WindowIcon(IntPtr h, int size)
    {
        try
        {
            IntPtr hIcon = IntPtr.Zero;
            foreach (int type in new[] { Native.ICON_BIG, Native.ICON_SMALL2, Native.ICON_SMALL })
            {
                Native.SendMessageTimeout(h, Native.WM_GETICON, new IntPtr(type), IntPtr.Zero,
                    Native.SMTO_ABORTIFHUNG, 50, out hIcon);
                if (hIcon != IntPtr.Zero) break;
            }
            if (hIcon == IntPtr.Zero) hIcon = Native.GetClassLongPtr(h, Native.GCLP_HICON);
            if (hIcon == IntPtr.Zero) hIcon = Native.GetClassLongPtr(h, Native.GCLP_HICONSM);
            if (hIcon == IntPtr.Zero) return null;

            using var ico = Icon.FromHandle(hIcon);
            using var bmp = ico.ToBitmap();
            var scaled = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(bmp, 0, 0, size, size);
            return scaled;
        }
        catch
        {
            return null;
        }
    }

    // ---------------- App-ID (für Store-Apps) ----------------

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pv);

    public static string? GetAumid(IntPtr hwnd)
    {
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == null) return null;
            try
            {
                var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
                if (store.GetValue(ref key, out var pv) != 0) return null;
                try
                {
                    return pv.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.ptr) : null;
                }
                finally
                {
                    PropVariantClear(ref pv);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch
        {
            return null;
        }
    }

    // ---------------- Verknüpfungen ----------------

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr pfd, uint flags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int cch, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, int reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    /// <summary>App-ID, die in einer Verknüpfung hinterlegt ist (z. B. „com.squirrel.Discord.Discord“).</summary>
    public static string? LnkAumid(string lnk)
    {
        object? obj = null;
        try
        {
            obj = new CShellLink();
            ((IPersistFile)obj).Load(lnk, 0);
            if (obj is not IPropertyStore store) return null;
            var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try { return pv.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.ptr) : null; }
            finally { PropVariantClear(ref pv); }
        }
        catch { return null; }
        finally
        {
            if (obj != null) Marshal.ReleaseComObject(obj);
        }
    }

    public static (string? target, string args) ResolveLnk(string lnk)
    {
        object? obj = null;
        try
        {
            obj = new CShellLink();
            ((IPersistFile)obj).Load(lnk, 0);
            var link = (IShellLinkW)obj;
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var args = new StringBuilder(2048);
            link.GetArguments(args, args.Capacity);
            var target = sb.ToString();
            return (target.Length > 0 ? target : null, args.ToString());
        }
        catch
        {
            return (null, "");
        }
        finally
        {
            if (obj != null) Marshal.ReleaseComObject(obj);
        }
    }
}

/// <summary>Ein angeheftetes Programm (aus Windows oder eigenes).</summary>
internal sealed class PinInfo
{
    public string Id = "";         // Verknüpfungspfad bzw. Eintrag in ExtraPins
    public string Key = "";        // Gruppenschlüssel (Exe-Pfad, "aumid:..." oder "lnk:...")
    public string Launch = "";
    public string IconSource = "";
    public string? Target;
    public string Name = "";
    public bool FromWindows;

    // Hinweise, um laufende Fenster dem Pin zuzuordnen, wenn der Pfad nicht exakt passt
    // (z. B. Discord: Pin startet Update.exe, das Fenster gehört zu app-1.0.x\Discord.exe)
    public string? MatchAumid;     // App-ID aus der Verknüpfung (Kleinbuchstaben)
    public string? MatchExe;       // Exe-Name, z. B. "discord.exe"
    public string? MatchDir;       // Ordner, in dem die Exe liegen muss (inkl. Unterordner)
}

internal static class Pins
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> MainExes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Bei manchen Programmen gehört das Fenster einem Hilfsprogramm, das allein gestartet nichts tut
    /// (Steam: bin\cef\…\steamwebhelper.exe). Dann das eigentliche Programm in einem Ordner darüber nehmen (steam.exe).
    /// </summary>
    public static string MainExe(string path)
    {
        const string helper = "webhelper.exe";
        if (!path.EndsWith(helper, StringComparison.OrdinalIgnoreCase)) return path;
        return MainExes.GetOrAdd(path, p =>
        {
            try
            {
                var name = Path.GetFileName(p)[..^helper.Length];
                if (name.Length == 0) return p;
                var dir = Path.GetDirectoryName(p);
                for (int i = 0; i < 5 && dir != null; i++, dir = Path.GetDirectoryName(dir))
                {
                    var main = Path.Combine(dir, name + ".exe");
                    if (File.Exists(main)) return main;
                }
            }
            catch { }
            return p;
        });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ManifestApps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Exe aus einem Xbox-Spieleordner (C:\XboxGames\…\Content): daneben liegt die appxmanifest.xml.
    /// Darüber kommt man an die App-ID und damit an das Icon aus dem App-Paket, auch ohne laufendes Fenster.
    /// null, wenn es kein installiertes Paket dazu gibt.
    /// </summary>
    public static string? ManifestApp(string exe)
    {
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (ManifestApps.TryGetValue(exe, out var known)) return known;
        try
        {
            var manifest = Path.Combine(Path.GetDirectoryName(exe) ?? "", "appxmanifest.xml");
            if (!File.Exists(manifest)) return null;
            var root = System.Xml.Linq.XDocument.Load(manifest).Root!;
            var name = root.Elements().FirstOrDefault(x => x.Name.LocalName == "Identity")?.Attribute("Name")?.Value;
            var appId = root.Descendants().FirstOrDefault(x => x.Name.LocalName == "Application")?.Attribute("Id")?.Value;
            if (name == null || appId == null) return null;
            var pm = new Windows.Management.Deployment.PackageManager();
            foreach (var pkg in pm.FindPackagesForUser(string.Empty))
            {
                if (!string.Equals(pkg.Id.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                var launch = AppsFolderPrefix + pkg.Id.FamilyName + "!" + appId;
                ManifestApps[exe] = launch;
                return launch;
            }
        }
        catch (Exception ex)
        {
            Log.Write($"App-Manifest: {ex.Message} für {exe}");
        }
        return null;
    }

    public static string WindowsPinFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    public const string AppsFolderPrefix = @"shell:AppsFolder\";

    /// <summary>
    /// Kurzer „Fingerabdruck“ aller Pins (Dateien, Reihenfolge, eigene Pins). Ändert er sich nicht,
    /// muss nichts neu geladen werden – das Auflösen der Verknüpfungen ist vergleichsweise teuer.
    /// </summary>
    public static string Signature(AppConfig cfg)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            if (Directory.Exists(WindowsPinFolder))
                foreach (var f in Directory.GetFiles(WindowsPinFolder, "*.lnk").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    sb.Append(f).Append('|').Append(File.GetLastWriteTimeUtc(f).Ticks).Append(';');
        }
        catch { sb.Append("err;"); }
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband");
            if (k?.GetValue("Favorites") is byte[] blob)
            {
                long sum = 0;
                for (int i = 0; i < blob.Length; i++) sum = sum * 31 + blob[i];
                sb.Append("fav:").Append(blob.Length).Append(':').Append(sum).Append(';');
            }
        }
        catch { }
        foreach (var e in cfg.ExtraPins) sb.Append("x:").Append(e.Path).Append('|').Append(e.Name).Append(';');
        foreach (var hdn in cfg.HiddenPins) sb.Append("h:").Append(hdn).Append(';');
        return sb.ToString();
    }

    public static List<PinInfo> Load(AppConfig cfg)
    {
        var list = new List<PinInfo>();
        var hidden = new HashSet<string>(cfg.HiddenPins, StringComparer.OrdinalIgnoreCase);

        try
        {
            if (Directory.Exists(WindowsPinFolder))
            {
                foreach (var lnk in OrderLikeWindows(Directory.GetFiles(WindowsPinFolder, "*.lnk").ToList()))
                {
                    if (hidden.Contains(lnk)) continue;
                    var (target, args) = WinShell.ResolveLnk(lnk);
                    string key = !string.IsNullOrEmpty(target) && string.IsNullOrWhiteSpace(args)
                        ? target.ToLowerInvariant()
                        : "lnk:" + lnk.ToLowerInvariant();
                    var (mExe, mDir) = MatchHints(target, args);
                    list.Add(new PinInfo
                    {
                        MatchAumid = WinShell.LnkAumid(lnk)?.ToLowerInvariant(),
                        MatchExe = mExe,
                        MatchDir = mDir,
                        Id = lnk,
                        Key = key,
                        Launch = lnk,
                        IconSource = lnk,
                        Target = target,
                        Name = Path.GetFileNameWithoutExtension(lnk),
                        FromWindows = true,
                    });
                }
            }
        }
        catch { /* Ordner nicht lesbar */ }

        bool repaired = false;
        foreach (var e in cfg.ExtraPins)
        {
            if (string.IsNullOrWhiteSpace(e.Path)) continue;
            // alter Pin auf eine Store-App mit Versionsordner → auf die feste App-ID umstellen
            if (IsPackagedPath(e.Path) && PackagedLaunch(e.Path) is { } fixedPath)
            {
                Log.Write($"Pin umgestellt: {e.Path} → {fixedPath}");
                e.Path = fixedPath;
                repaired = true;
            }
            if (MainExe(e.Path) is var main && main != e.Path)
            {
                Log.Write($"Pin umgestellt: {e.Path} → {main}");
                string oldKey = e.Path.ToLowerInvariant(), newKey = main.ToLowerInvariant();
                cfg.TaskbarOrder = cfg.TaskbarOrder.Select(k => k == oldKey ? newKey : k).Distinct().ToList(); // Platz in der Leiste behalten
                e.Path = main;
                e.Name = Path.GetFileNameWithoutExtension(main) is { Length: > 0 } n ? char.ToUpper(n[0]) + n[1..] : "";
                repaired = true;
            }
            bool app = e.Path.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase);
            list.Add(new PinInfo
            {
                Id = e.Path,
                Key = app ? "aumid:" + e.Path[AppsFolderPrefix.Length..].ToLowerInvariant() : e.Path.ToLowerInvariant(),
                Launch = e.Path,
                IconSource = e.Path,
                Name = string.IsNullOrWhiteSpace(e.Name) ? Path.GetFileNameWithoutExtension(e.Path) : e.Name,
                FromWindows = false,
                MatchAumid = app ? e.Path[AppsFolderPrefix.Length..].ToLowerInvariant() : null,
                MatchExe = app ? null : MatchHints(e.Path, "").exe,
                MatchDir = app ? null : MatchHints(e.Path, "").dir,
            });
        }
        if (repaired) cfg.Save();
        return list;
    }

    /// <summary>
    /// Woran man die Fenster eines Pins erkennt: Exe-Name und Ordner. Startprogramme wie Discords
    /// „Update.exe --processStart Discord.exe“ werden aufgelöst. Andere Verknüpfungen mit Parametern
    /// (z. B. ein Steam-Spiel über steam.exe) bekommen keinen Exe-Hinweis – sonst würden sie fremde Fenster schlucken.
    /// </summary>
    private static (string? exe, string? dir) MatchHints(string? target, string args)
    {
        if (string.IsNullOrEmpty(target)) return (null, null);
        string? dir;
        try { dir = Path.GetDirectoryName(target)?.ToLowerInvariant(); } catch { return (null, null); }
        if (dir != null && !dir.EndsWith('\\')) dir += "\\";
        if (string.IsNullOrWhiteSpace(args))
            return (Path.GetFileName(target).ToLowerInvariant(), dir);
        var m = System.Text.RegularExpressions.Regex.Match(args, @"--processStart(?:=|\s+)""?([^""\s]+\.exe)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? (Path.GetFileName(m.Groups[1].Value).ToLowerInvariant(), dir) : (null, null);
    }

    public static bool IsPackagedPath(string path) =>
        path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pfad in einem Store-/MSIX-Paketordner („…\WindowsApps\Claude_5.1.0_x64__abc\app\claude.exe“)
    /// in einen festen Start über die App-ID umwandeln („shell:AppsFolder\…“). null, wenn nicht möglich.
    /// </summary>
    public static string? PackagedLaunch(string path)
    {
        try
        {
            int i = path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            var folder = path[(i + 13)..].Split('\\')[0];
            var parts = folder.Split('_');
            if (parts.Length < 2) return null;
            var family = parts[0] + "_" + parts[^1];
            var pm = new Windows.Management.Deployment.PackageManager();
            foreach (var pkg in pm.FindPackagesForUser(string.Empty, family))
            {
                var entries = pkg.GetAppListEntries();
                if (entries.Count == 0) continue;
                return AppsFolderPrefix + entries[0].AppUserModelId;
            }
        }
        catch (Exception ex)
        {
            Log.Write("Store-App auflösen: " + ex.Message);
        }
        return null;
    }

    /// <summary>
    /// Reihenfolge wie in der Windows-Taskleiste: Windows speichert sie binär unter Taskband\Favorites.
    /// Die Dateinamen stehen dort als Text drin – ihre Position ergibt die Reihenfolge.
    /// </summary>
    private static List<string> OrderLikeWindows(List<string> files)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband");
            if (k?.GetValue("Favorites") is byte[] blob && blob.Length > 2)
            {
                var even = Encoding.Unicode.GetString(blob);
                var odd = Encoding.Unicode.GetString(blob, 1, blob.Length - 1);
                int Pos(string f)
                {
                    var name = Path.GetFileName(f);
                    int a = even.IndexOf(name, StringComparison.OrdinalIgnoreCase);
                    int b = odd.IndexOf(name, StringComparison.OrdinalIgnoreCase);
                    if (a < 0 && b < 0) return int.MaxValue;
                    if (a < 0) return b * 2 + 1;
                    if (b < 0) return a * 2;
                    return Math.Min(a * 2, b * 2 + 1);
                }
                return files.OrderBy(Pos).ThenBy(File.GetCreationTimeUtc).ToList();
            }
        }
        catch { }
        return files.OrderBy(File.GetCreationTimeUtc).ToList();
    }
}
