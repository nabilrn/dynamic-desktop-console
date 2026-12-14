using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Ddc;

namespace WindowsChecks;

// Lab-only code, invoked explicitly on the disposable GitHub Windows desktop. Windows exposes
// per-source DPI steps through the display configuration API. Always restore the original mode.
internal static class DpiMatrix
{
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    struct DisplayPath
    {
        [FieldOffset(0)]
        public long Adapter;

        [FieldOffset(8)]
        public uint Source;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct Header
    {
        public int Type,
            Size;
        public long Adapter;
        public uint Source;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct Range
    {
        public Header Header;
        public int Min,
            Current,
            Max;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct Setting
    {
        public Header Header;
        public int Relative;
    }

    [DllImport("user32")]
    static extern int GetDisplayConfigBufferSizes(uint flags, out uint p, out uint m);

    [DllImport("user32")]
    static extern int QueryDisplayConfig(
        uint flags,
        ref uint p,
        [Out] DisplayPath[] paths,
        ref uint m,
        [Out] byte[] modes,
        nint topology
    );

    [DllImport("user32", EntryPoint = "DisplayConfigGetDeviceInfo")]
    static extern int Read(ref Range range);

    [DllImport("user32", EntryPoint = "DisplayConfigSetDeviceInfo")]
    static extern int Set(ref Setting level);

    [DllImport("user32")]
    static extern uint GetDpiForWindow(nint h);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string? device, int index, [In, Out] byte[] mode);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern int ChangeDisplaySettings(byte[] mode, uint flags);

    static byte[] Mode(int index)
    {
        byte[] bytes = new byte[220];
        BitConverter.GetBytes((short)bytes.Length).CopyTo(bytes, 68);
        return EnumDisplaySettings(null, index, bytes) ? bytes : [];
    }

    public static async Task Run(Func<BrowserTile, bool, Task> verify)
    {
        var original = Mode(-1);
        if (original.Length == 0)
            throw new InvalidOperationException("Cannot query test display mode.");
        var best = original;
        static int Area(byte[] m) => BitConverter.ToInt32(m, 172) * BitConverter.ToInt32(m, 176);
        for (int i = 0; Mode(i) is { Length: > 0 } mode; i++)
            if (Area(mode) > Area(best) && BitConverter.ToInt32(mode, 168) == 32)
                best = mode;
        int changeResult = best == original ? 0 : ChangeDisplaySettings(best, 0);
        bool resolutionChanged = best != original && changeResult == 0;
        var active = Mode(-1);
        Console.WriteLine(
            $"DPI lab maximum mode {BitConverter.ToInt32(best, 172)}x{BitConverter.ToInt32(best, 176)}, active {BitConverter.ToInt32(active, 172)}x{BitConverter.ToInt32(active, 176)}, mode status {changeResult}"
        );
        try
        {
            await Task.Delay(600);
            if (GetDisplayConfigBufferSizes(2, out uint n, out uint m) != 0 || n != 1)
                throw new InvalidOperationException("Expected one virtual test display.");
            var paths = new DisplayPath[n];
            if (QueryDisplayConfig(2, ref n, paths, ref m, new byte[m * 64], 0) != 0)
                throw new InvalidOperationException("Test display path unavailable.");
            var header = new Header
            {
                Type = -3,
                Size = Marshal.SizeOf<Range>(),
                Adapter = paths[0].Adapter,
                Source = paths[0].Source,
            };
            var range = new Range { Header = header };
            var result = Read(ref range);
            if (result != 0)
            {
                Console.WriteLine(
                    $"DPI LAB LIMIT: virtual display rejected DPI range query ({result})"
                );
                return;
            }
            header.Type = -4;
            header.Size = Marshal.SizeOf<Setting>();
            var setting = new Setting { Header = header, Relative = range.Current };
            try
            {
                int[] steps = [96, 120, 144, 192];
                int[] indices = [0, 1, 2, 4]; // Windows includes 175% between 150% and 200%.
                for (int i = 0; i < steps.Length; i++)
                {
                    setting.Relative = indices[i] + range.Min;
                    int status = Set(ref setting);
                    if (status != 0)
                    {
                        Console.WriteLine(
                            $"DPI LAB LIMIT: {steps[i]} DPI unavailable (status {status}, steps {range.Min}..{range.Max})"
                        );
                        continue;
                    }
                    await Task.Delay(700);
                    var window = new Window
                    {
                        Left = 0,
                        Top = 0,
                        WindowStyle = WindowStyle.None,
                        ResizeMode = ResizeMode.NoResize,
                        Width = 400,
                        Height = 300,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                    };
                    var model = new Panel
                    {
                        StartupUrl = "http://127.0.0.1:8765/?panel=dpi&desktop=1",
                        Name = "DPI",
                        Viewport = new() { Mode = ViewportMode.Native },
                    };
                    string data = System.IO.Directory.CreateTempSubdirectory().FullName;
                    var session = new BrowserSession(window, data);
                    using var tile = new BrowserTile(
                        model,
                        session,
                        () => { },
                        () => { },
                        (_, _) => { }
                    );
                    window.Content = tile.Surface;
                    window.Show();
                    window.Activate();
                    try
                    {
                        var dpi = GetDpiForWindow(new WindowInteropHelper(window).Handle);
                        Console.WriteLine(
                            $"Requested DPI {steps[i]}, actual HWND DPI {dpi}, WPF {VisualTreeHelper.GetDpi(window).DpiScaleX}"
                        );
                        if (dpi != steps[i] && setting.Relative > range.Max)
                        {
                            Console.WriteLine($"DPI LAB LIMIT: OS clamped {steps[i]} DPI to {dpi}");
                            continue;
                        }
                        if (dpi != steps[i])
                            throw new Exception("HWND DPI does not match requested scale.");
                        await tile.Start();
                        for (int j = 0; j < 100 && tile.State != "Loaded"; j++)
                            await Task.Delay(100);
                        var native = await tile.Core!.ExecuteScriptAsync("devicePixelRatio");
                        if (
                            Math.Abs(
                                double.Parse(
                                    native,
                                    System.Globalization.CultureInfo.InvariantCulture
                                )
                                    - dpi / 96.0
                            ) > .01
                        )
                            throw new Exception("Unexpected native DPR " + native);
                        model.Viewport = new();
                        tile.Apply();
                        await verify(tile, true);
                        // Use exact physical rectangles from both requested canvases. Physical TV
                        // size is intentionally outside the scope of this hosted renderer check.
                        var screen = Displays.Read().Single(d => d.Primary);
                        foreach (int width in new[] { 1920, 3840 })
                        foreach (int count in new[] { 2, 3 })
                        {
                            var bounds = new GridSize(count, count).Tile(
                                new Bounds(0, 0, width, width * 9 / 16),
                                0
                            );
                            Displays.Place(window, bounds);
                            await Task.Delay(200);
                            var extent = tile.View.PointToScreen(
                                new Point(tile.View.ActualWidth, tile.View.ActualHeight)
                            );
                            var origin = tile.View.PointToScreen(new Point(0, 0));
                            if (
                                Math.Abs(extent.X - origin.X - bounds.Width) > 1.01
                                || Math.Abs(extent.Y - origin.Y - bounds.Height) > 1.01
                            )
                                throw new Exception(
                                    $"Wrong fitted bounds: {extent - origin}, expected {bounds}"
                                );
                            await verify(
                                tile,
                                extent.X <= screen.Area.Width && extent.Y <= screen.Area.Height
                            );
                            Console.WriteLine(
                                $"PASS {width} wall {count}x{count} physical tile {bounds.Width}x{bounds.Height} at {dpi} DPI"
                            );
                        }
                        Console.WriteLine(
                            $"PASS actual Windows {dpi * 100 / 96}% DPI with native DPR {native}"
                        );
                    }
                    finally
                    {
                        window.Close();
                        session.CloseDialogs();
                    }
                }
            }
            finally
            {
                setting.Relative = range.Current;
                Set(ref setting);
            }
        }
        finally
        {
            if (resolutionChanged)
                ChangeDisplaySettings(original, 0);
        }
    }
}
