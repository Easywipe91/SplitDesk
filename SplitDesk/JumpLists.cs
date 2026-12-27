using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SplitDesk;

/// <summary>
/// Sprunglisten: Aufgaben und zuletzt verwendete Dateien, die Programme für den Rechtsklick auf ihr
/// Taskleisten-Symbol hinterlegen. Eigene Einträge stehen in „CustomDestinations“ (je App eine Datei, deren
/// Name aus der App-ID berechnet wird), zuletzt verwendete Dateien liefert Windows über IApplicationDocumentLists.
/// </summary>
internal static class JumpLists
{
    /// <summary>Entweder eine Verknüpfung (<see cref="Link"/>, Inhalt einer .lnk-Datei) oder ein Pfad.</summary>
    public sealed record Entry(string Text, Bitmap? Icon, byte[]? Link, string? Path);

    public sealed record Section(string Title, List<Entry> Entries);

    private const int MaxPerSection = 8, MaxTasks = 10, MaxTotal = 16;

    /// <param name="ids">mögliche App-IDs</param>
    /// <param name="exes">Programmdateien, an denen die Liste zur Not erkannt wird</param>
    public sealed record Query(List<string> Ids, List<string> Exes, bool Explorer);

    /// <summary>
    /// Im Hintergrund laden – Dateien auf einem gerade nicht erreichbaren Netzlaufwerk dürfen die Leiste nicht aufhalten.
    /// </summary>
    public static Task<List<Section>> LoadAsync(Query query)
    {
        var done = new TaskCompletionSource<List<Section>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.SetResult(Load(query)); }
            catch (Exception ex)
            {
                Log.WriteLimited("jumplist", "Sprungliste: " + ex.Message);
                done.TrySetResult(new List<Section>());
            }
        }) { IsBackground = true, Name = "Sprungliste" };
        thread.SetApartmentState(ApartmentState.STA); // Shell-Verknüpfungen brauchen das
        thread.Start();
        return done.Task;
    }

    private static List<Section> Load(Query q)
    {
        var result = new List<Section>();
        if (q.Explorer)
        {
            var places = QuickAccess();
            if (places.Count > 0) result.Add(new Section(L.T("Schnellzugriff", "Quick access"), places));
            return result;
        }

        var ids = q.Ids.Concat(q.Exes.SelectMany(PathIds)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var file = FindCustom(ids, q.Exes);
        Section? tasks = null;
        bool known = false;
        if (file != null)
        {
            foreach (var c in Parse(file))
            {
                if (c.Known != 0)
                {
                    known = true;
                    var docs = Documents(ids, frequent: c.Known == 1);
                    if (docs.Count > 0) result.Add(new Section(c.Known == 1 ? L.T("Häufig", "Frequent") : L.T("Zuletzt verwendet", "Recent"), docs));
                }
                else if (c.Entries.Count == 0) continue;
                else if (c.Title == null) tasks = new Section(L.T("Aufgaben", "Tasks"), c.Entries.Take(MaxTasks).ToList());
                else result.Add(new Section(c.Title, c.Entries.Take(MaxPerSection).ToList()));
            }
        }
        // Ohne eigene Kategorien zeigt Windows die zuletzt verwendeten Dateien
        if (!known && result.Count == 0)
        {
            var docs = Documents(ids, frequent: false);
            if (docs.Count > 0) result.Add(new Section(L.T("Zuletzt verwendet", "Recent"), docs));
        }

        // Aufgaben stehen wie bei Windows unten und gehen beim Platz vor
        int left = MaxTotal - (tasks?.Entries.Count ?? 0);
        for (int i = 0; i < result.Count; i++)
        {
            var keep = result[i].Entries.Take(Math.Max(0, left)).ToList();
            left -= keep.Count;
            result[i] = result[i] with { Entries = keep };
        }
        result.RemoveAll(s => s.Entries.Count == 0);
        if (tasks != null) result.Add(tasks);
        return result;
    }

    // ---------------- Öffnen ----------------

    private static int _linkNo;

    /// <summary>Eintrag starten – ohne Adminrechte, auch wenn SplitDesk welche hat.</summary>
    /// <param name="exe">Programm, mit dem eine Datei geöffnet wird (null = Standardprogramm)</param>
    public static void Open(Entry e, string? exe) => Task.Run(() =>
    {
        try
        {
            var link = e.Link;
            if (link == null)
            {
                if (e.Path == null) return;
                if (exe == null) { Win.Open(e.Path); return; }
                link = OnSta(() => MakeLink(exe, $"\"{e.Path}\""));
            }
            var dir = Path.Combine(Path.GetTempPath(), "SplitDesk");
            Directory.CreateDirectory(dir);
            // reihum wenige Dateien, damit sich nichts ansammelt
            var file = Path.Combine(dir, $"sprung{Interlocked.Increment(ref _linkNo) % 8}.lnk");
            File.WriteAllBytes(file, link);
            Win.Open(file);
        }
        catch (Exception ex) { Log.Write("Sprungliste öffnen: " + ex.Message); }
    });

    private static T OnSta<T>(Func<T> work)
    {
        T value = default!;
        Exception? error = null;
        var t = new Thread(() => { try { value = work(); } catch (Exception ex) { error = ex; } }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        return error == null ? value : throw error;
    }

    private static byte[] MakeLink(string exe, string args)
    {
        var obj = new CShellLink();
        try
        {
            var link = (IShellLinkW)obj;
            link.SetPath(exe);
            link.SetArguments(args);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? "");
            return Bytes((IPersistStream)obj);
        }
        finally { Marshal.ReleaseComObject(obj); }
    }

    // ---------------- App-ID → Datei ----------------

    private static string CustomDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Recent\CustomDestinations");

    /// <summary>App-IDs, die Windows Programmen ohne eigene ID gibt: der Pfad, Systemordner als Kennung.</summary>
    private static IEnumerable<string> PathIds(string exe)
    {
        foreach (var (folder, guid) in new[]
                 {
                     (Environment.SpecialFolder.ProgramFiles, "{6D809377-6AF0-444B-8957-A3773F02200E}"),
                     (Environment.SpecialFolder.ProgramFilesX86, "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}"),
                     (Environment.SpecialFolder.System, "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}"),
                     (Environment.SpecialFolder.Windows, "{F38BF404-1D43-42F2-9305-67DE0B28FC23}"),
                 })
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length > 0 && exe.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            {
                yield return guid + exe[root.Length..];
                break;
            }
        }
        yield return exe;
    }

    private static readonly ulong[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        ulong c = (ulong)i;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0x92C64265D32139A4 : c >> 1;
        return c;
    }).ToArray();

    /// <summary>Dateiname zur App-ID (CRC-64 über die Großbuchstaben in UTF-16).</summary>
    internal static string Hash(string id)
    {
        ulong c = ulong.MaxValue;
        foreach (var b in Encoding.Unicode.GetBytes(id.ToUpperInvariant())) c = CrcTable[(byte)(c ^ b)] ^ c >> 8;
        return c.ToString("x");
    }

    private static string? FindCustom(List<string> ids, List<string> exes)
    {
        if (!Directory.Exists(CustomDir)) return null;
        var byId = ids.Select(id => new FileInfo(Path.Combine(CustomDir, Hash(id) + ".customDestinations-ms")))
            .Where(f => f.Exists && f.Length > 24).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        if (byId != null) return byId.FullName;

        // Manche Programme (Firefox, Steam) geben sich zur Laufzeit eine ID, die von außen nicht lesbar ist.
        // Dann die Liste nehmen, deren Einträge dieses Programm starten.
        foreach (var f in new DirectoryInfo(CustomDir).GetFiles("*.customDestinations-ms")
                     .Where(f => f.Length > 24).OrderByDescending(f => f.LastWriteTimeUtc))
            if (Targets(f).Any(t => exes.Contains(t, StringComparer.OrdinalIgnoreCase)))
                return f.FullName;
        return null;
    }

    private static readonly Dictionary<string, (DateTime Time, long Length, string[] Targets)> TargetCache = new();

    private static string[] Targets(FileInfo f)
    {
        lock (TargetCache)
            if (TargetCache.TryGetValue(f.FullName, out var c) && c.Time == f.LastWriteTimeUtc && c.Length == f.Length)
                return c.Targets;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Read(f.FullName, (_, _) => { }, (_, link, _) =>
        {
            var path = LinkPath((IShellLinkW)link);
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) found.Add(path);
        });
        var targets = found.ToArray();
        lock (TargetCache) TargetCache[f.FullName] = (f.LastWriteTimeUtc, f.Length, targets);
        return targets;
    }

    // ---------------- Datei lesen ----------------

    /// <summary>Known: 1 = häufig, 2 = zuletzt verwendet. Title = null: Aufgaben.</summary>
    private sealed record Category(int Known, string? Title, List<Entry> Entries);

    private static List<Category> Parse(string file)
    {
        var list = new List<Category>();
        Read(file, (known, title) => list.Add(new Category(known, title == null ? null : Indirect(title), new List<Entry>())),
            (_, link, bytes) =>
            {
                if (list[^1].Entries.Count < MaxTasks && FromLink(link, bytes) is { } e) list[^1].Entries.Add(e);
            });
        return list;
    }

    /// <summary>
    /// Aufbau: 12 Byte Kopf (Version, Anzahl Kategorien, 0), dann je Kategorie der Typ (0 = eigene mit Namen,
    /// 1 = bekannte, 2 = Aufgaben), die Einträge (Klassen-ID + Verknüpfung) und eine Endmarke.
    /// </summary>
    private static void Read(string file, Action<int, string?> category, Action<int, object, byte[]> entry)
    {
        byte[] data;
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            data = new byte[Math.Min(fs.Length, 8 << 20)];
            fs.ReadExactly(data);
        }
        var stream = SHCreateMemStream(data, (uint)data.Length);
        if (stream == null) return;
        try
        {
            int pos = 12;
            int Int() { var v = BitConverter.ToInt32(data, pos); pos += 4; return v; }
            int categories = BitConverter.ToInt32(data, 4);
            for (int c = 0; c < categories && pos + 8 <= data.Length; c++)
            {
                int type = Int(), count = 0;
                if (type == 0)
                {
                    int chars = BitConverter.ToUInt16(data, pos);
                    var name = Encoding.Unicode.GetString(data, pos + 2, chars * 2);
                    pos += 2 + chars * 2;
                    count = Int();
                    category(0, name);
                }
                else if (type == 1) category(Int(), "");
                else if (type == 2) { count = Int(); category(0, null); }
                else return;

                for (int i = 0; i < count; i++)
                {
                    var clsid = new Guid(data.AsSpan(pos, 16));
                    pos += 16;
                    if (clsid != typeof(CShellLink).GUID) return; // unbekannte Art: Länge nicht feststellbar
                    var obj = new CShellLink();
                    try
                    {
                        stream.Seek(pos, 0, IntPtr.Zero);
                        if (((IPersistStream)obj).Load(stream) != 0) return;
                        int end = (int)Position(stream);
                        if (end <= pos || end > data.Length) return;
                        entry(c, obj, data[pos..end]);
                        pos = end;
                    }
                    finally { Marshal.ReleaseComObject(obj); }
                }
                if (Int() != unchecked((int)0xBABFFBAB)) return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or COMException or InvalidCastException)
        {
            // Datei anders aufgebaut als gedacht: behalten, was bis hier gelesen wurde
            Log.WriteLimited("jumplist-read", $"Sprungliste {Path.GetFileName(file)}: {ex.Message}");
        }
        finally { Marshal.ReleaseComObject(stream); }
    }

    private static Entry? FromLink(object obj, byte[] bytes)
    {
        var link = (IShellLinkW)obj;
        var store = obj as IPropertyStore;
        if (store != null && Property(store, AppModel, 6) is true) return null; // Trennlinie
        var path = LinkPath(link);
        var text = Indirect(store != null ? Property(store, Summary, 2) as string : null);
        if (string.IsNullOrWhiteSpace(text))
        {
            var sb = new StringBuilder(1024);
            link.GetDescription(sb, sb.Capacity);
            text = Indirect(sb.ToString());
        }
        if (string.IsNullOrWhiteSpace(text)) text = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(text)) return null;

        var icon = new StringBuilder(1024);
        link.GetIconLocation(icon, icon.Capacity, out int index);
        var source = Environment.ExpandEnvironmentVariables(icon.ToString());
        var image = source.Length > 0 ? ExtractIcon(source, index) : null;
        if (image == null && path.Length > 0 && (File.Exists(path) || Directory.Exists(path))) image = WinShell.ShellIcon(path, 32);
        return new Entry(OneLine(text), image, bytes, null);
    }

    private static string LinkPath(IShellLinkW link)
    {
        var sb = new StringBuilder(1024);
        link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
        return Environment.ExpandEnvironmentVariables(sb.ToString());
    }

    private static string OneLine(string text)
    {
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > 60 ? text[..59].TrimEnd() + "…" : text;
    }

    // ---------------- Zuletzt verwendete Dateien ----------------

    private static List<Entry> Documents(List<string> ids, bool frequent)
    {
        foreach (var id in ids)
        {
            object? lists = null;
            try
            {
                lists = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("86bec222-30f2-47e0-9f25-60d11cd75c28"))!);
                var docs = (IApplicationDocumentLists)lists!;
                if (docs.SetAppID(id) != 0) continue;
                var iid = typeof(IObjectArray).GUID;
                if (docs.GetList(frequent ? 1 : 0, MaxPerSection, ref iid, out var array) != 0 || array == null) continue;
                array.GetCount(out uint n);
                var result = new List<Entry>();
                for (uint i = 0; i < n && result.Count < MaxPerSection; i++)
                {
                    var unknown = new Guid("00000000-0000-0000-C000-000000000046");
                    if (array.GetAt(i, ref unknown, out var item) != 0) continue;
                    try
                    {
                        if (item is IShellItem si)
                        {
                            if (si.GetDisplayName(0x80058000 /* Pfad */, out var path) != 0 || string.IsNullOrEmpty(path)) continue;
                            var name = Path.GetFileName(path.TrimEnd('\\'));
                            result.Add(new Entry(OneLine(name.Length > 0 ? name : path), DocumentIcon(path), null, path));
                        }
                        else if (item is IShellLinkW && item is IPersistStream ps && FromLink(item, Bytes(ps)) is { } e) result.Add(e);
                    }
                    finally { Marshal.ReleaseComObject(item); }
                }
                if (result.Count > 0) return result;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException) { /* keine Liste für diese ID */ }
            finally { if (lists != null) Marshal.ReleaseComObject(lists); }
        }
        return new List<Entry>();
    }

    /// <summary>Netzwerkdateien nicht anfassen – das NAS könnte aus sein. Dann nur das Symbol des Dateityps.</summary>
    private static Bitmap? DocumentIcon(string path)
    {
        bool remote = path.StartsWith(@"\\");
        try { remote |= path.Length > 2 && path[1] == ':' && new DriveInfo(path[..1]).DriveType == DriveType.Network; }
        catch (ArgumentException) { }
        return remote ? TypeIcon(path) : WinShell.ShellIcon(path, 32);
    }

    /// <summary>Angeheftete und häufig benutzte Ordner des Explorers.</summary>
    private static List<Entry> QuickAccess()
    {
        var list = new List<Entry>();
        dynamic? shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
        dynamic? folder = shell?.NameSpace("shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}");
        if (folder == null) return list;
        foreach (dynamic item in folder.Items())
        {
            if (!(bool)item.IsFolder) continue;
            string path = item.Path, name = item.Name;
            if (string.IsNullOrEmpty(path) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            bool plain = path.StartsWith(@"\\") || path.Length > 1 && path[1] == ':';
            list.Add(new Entry(OneLine(name), plain ? DocumentIcon(path) : WinShell.ShellIcon(path, 32), null, plain ? path : "shell:" + path));
            if (list.Count >= 12) break;
        }
        return list;
    }

    // ---------------- Hilfen ----------------

    private static readonly Guid AppModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Summary = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9");

    private static object? Property(IPropertyStore store, Guid fmtid, uint pid)
    {
        var key = new PROPERTYKEY { fmtid = fmtid, pid = pid };
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try
        {
            return pv.vt switch
            {
                31 => Marshal.PtrToStringUni(pv.ptr),          // VT_LPWSTR
                8 => Marshal.PtrToStringBSTR(pv.ptr),          // VT_BSTR
                11 => (pv.ptr.ToInt64() & 0xFFFF) != 0,        // VT_BOOL
                _ => null,
            };
        }
        finally { PropVariantClear(ref pv); }
    }

    /// <summary>„@datei.dll,-123“ in den eigentlichen Text umwandeln.</summary>
    private static string? Indirect(string? text)
    {
        if (string.IsNullOrEmpty(text) || text[0] != '@') return text;
        var sb = new StringBuilder(1024);
        return SHLoadIndirectString(text, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : null;
    }

    private static Bitmap? ExtractIcon(string file, int index)
    {
        if (!File.Exists(file)) return null;
        if (SHDefExtractIcon(file, index, 0, out var large, out var small, 32 | 16 << 16) != 0) return null;
        try { return ToBitmap(large != IntPtr.Zero ? large : small); }
        finally
        {
            if (large != IntPtr.Zero) DestroyIcon(large);
            if (small != IntPtr.Zero) DestroyIcon(small);
        }
    }

    private static Bitmap? TypeIcon(string path)
    {
        bool folder = Path.GetExtension(path).Length == 0;
        var info = new SHFILEINFO();
        if (SHGetFileInfo(path, folder ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), 0x100 | 0x10 /* Symbol, nur nach Name */) == IntPtr.Zero)
            return null;
        try { return ToBitmap(info.hIcon); }
        finally { DestroyIcon(info.hIcon); }
    }

    private static Bitmap? ToBitmap(IntPtr icon)
    {
        if (icon == IntPtr.Zero) return null;
        try { using var i = Icon.FromHandle(icon); return i.ToBitmap(); }
        catch (ArgumentException) { return null; }
    }

    private static byte[] Bytes(IPersistStream source)
    {
        var s = SHCreateMemStream(null, 0)!;
        try
        {
            Marshal.ThrowExceptionForHR(source.Save(s, false));
            var bytes = new byte[Position(s)];
            s.Seek(0, 0, IntPtr.Zero);
            s.Read(bytes, bytes.Length, IntPtr.Zero);
            return bytes;
        }
        finally { Marshal.ReleaseComObject(s); }
    }

    private static long Position(IStream s)
    {
        var p = Marshal.AllocHGlobal(8);
        try { s.Seek(0, 1, p); return Marshal.ReadInt64(p); }
        finally { Marshal.FreeHGlobal(p); }
    }

    [DllImport("shlwapi.dll")] private static extern IStream? SHCreateMemStream(byte[]? data, uint length);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int SHLoadIndirectString(string source, StringBuilder text, int size, IntPtr reserved);
    [DllImport("shell32.dll", EntryPoint = "SHDefExtractIconW", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIcon(string file, int index, uint flags, out IntPtr large, out IntPtr small, uint size);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pv);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr ptr; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [ComImport, Guid("3c594f9f-9f30-47a1-979a-c9e83d3d0a06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationDocumentLists
    {
        [PreserveSig] int SetAppID([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int GetList(int type, uint count, ref Guid riid, out IObjectArray? list);
    }

    [ComImport, Guid("92CA9DCD-5622-4bba-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object item);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string? name);
    }

    [ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistStream
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load(IStream stream);
        [PreserveSig] int Save(IStream stream, [MarshalAs(UnmanagedType.Bool)] bool clearDirty);
        void GetSizeMax(out long size);
    }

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
}
