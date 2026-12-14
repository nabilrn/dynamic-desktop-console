using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Ddc;

internal sealed record Display(
    string Id,
    string Name,
    Bounds Area,
    bool Primary,
    uint Dpi,
    uint Rotation,
    double? Inches,
    bool Unique
)
{
    public override string ToString() =>
        $"{Name} · {Area.Width}×{Area.Height} · {Dpi * 100 / 96}% · {(Area.Width >= Area.Height ? "landscape" : "portrait")} · ({Area.X}, {Area.Y}){(Primary ? " · primary" : "")}{(Unique ? "" : " · mirrored / unidentified")}";
}

internal static class Displays
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left,
            Top,
            Right,
            Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Info
    {
        public int Size;
        public Rect Monitor,
            Work;
        public int Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    // DISPLAYCONFIG_PATH_INFO has 4-byte packing, including its two LUIDs.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    struct DisplayPath
    {
        [FieldOffset(0)]
        public long SourceAdapter;

        [FieldOffset(8)]
        public uint SourceId;

        [FieldOffset(20)]
        public long TargetAdapter;

        [FieldOffset(28)]
        public uint TargetId;

        [FieldOffset(40)]
        public uint Rotation;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct Header
    {
        public uint Type,
            Size;
        public long Adapter;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    struct Source
    {
        public Header Header;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Name;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    struct Target
    {
        public Header Header;
        public uint Flags,
            Technology;
        public ushort Maker,
            Product;
        public uint Connector;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string Name;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Path;
    }

    delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);

    [DllImport("user32")]
    static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback cb, nint data);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfo(nint monitor, ref Info info);

    [DllImport("shcore")]
    static extern int GetDpiForMonitor(nint h, int kind, out uint x, out uint y);

    [DllImport("user32")]
    static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32")]
    static extern int QueryDisplayConfig(
        uint flags,
        ref uint count,
        [Out] DisplayPath[] paths,
        ref uint modes,
        [Out] byte[] info,
        nint topology
    );

    [DllImport("user32", EntryPoint = "DisplayConfigGetDeviceInfo")]
    static extern int SourceInfo(ref Source info);

    [DllImport("user32", EntryPoint = "DisplayConfigGetDeviceInfo")]
    static extern int TargetInfo(ref Target info);

    [DllImport("user32", SetLastError = true)]
    static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);

    static double? Diagonal(string path)
    {
        var parts = path.Split('#');
        if (parts.Length != 4 || !parts[0].EndsWith("DISPLAY", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\DISPLAY\"
                    + parts[1]
                    + "\\"
                    + parts[2]
                    + @"\Device Parameters"
            );
            if (key?.GetValue("EDID") is byte[] { Length: >= 128 } e && e[21] > 0 && e[22] > 0)
                return Math.Round(Math.Sqrt(e[21] * e[21] + e[22] * e[22]) / 2.54, 1);
        }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        return null;
    }

    public static List<Display> Read()
    {
        var names = new List<(string Source, Target Target, uint Rotation)>();
        if (GetDisplayConfigBufferSizes(2, out var n, out var m) == 0)
        {
            var paths = new DisplayPath[n];
            if (QueryDisplayConfig(2, ref n, paths, ref m, new byte[m * 64], 0) == 0)
                foreach (var p in paths.Take((int)n))
                {
                    var s = new Source
                    {
                        Header = new()
                        {
                            Type = 1,
                            Size = (uint)Marshal.SizeOf<Source>(),
                            Adapter = p.SourceAdapter,
                            Id = p.SourceId,
                        },
                    };
                    var t = new Target
                    {
                        Header = new()
                        {
                            Type = 2,
                            Size = (uint)Marshal.SizeOf<Target>(),
                            Adapter = p.TargetAdapter,
                            Id = p.TargetId,
                        },
                    };
                    if (SourceInfo(ref s) == 0 && TargetInfo(ref t) == 0)
                        names.Add((s.Name, t, p.Rotation));
                    else
                        return [];
                }
        }
        List<Display> result = [];
        EnumDisplayMonitors(
            0,
            0,
            (h, dc, r, data) =>
            {
                var i = new Info { Size = Marshal.SizeOf<Info>() };
                if (!GetMonitorInfo(h, ref i))
                    return true;
                var matches = names.Where(x => x.Source == i.Device).ToArray();
                var t = matches.FirstOrDefault();
                var b = i.Monitor;
                GetDpiForMonitor(h, 0, out var dpi, out _);
                string id = t.Target.Path ?? "";
                result.Add(
                    new(
                        id,
                        string.IsNullOrWhiteSpace(t.Target.Name) ? i.Device : t.Target.Name,
                        new(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top),
                        (i.Flags & 1) != 0,
                        dpi == 0 ? 96 : dpi,
                        t.Rotation,
                        Diagonal(id),
                        matches.Length == 1
                            && id.Length > 0
                            && names.Count(x => x.Target.Path == id) == 1
                    )
                );
                return true;
            },
            0
        );
        return result;
    }

    public static void Place(Window window, Bounds b)
    {
        if (
            !SetWindowPos(
                new WindowInteropHelper(window).EnsureHandle(),
                0,
                b.X,
                b.Y,
                b.Width,
                b.Height,
                0x14
            )
        )
            throw new System.ComponentModel.Win32Exception();
    }
}
