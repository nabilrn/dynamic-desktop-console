using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Ddc;

internal sealed class Wall : Window
{
    readonly Canvas canvas = new() { ClipToBounds = true, Background = Brushes.Black };
    readonly Dictionary<int, BrowserTile> tiles = [];
    readonly Dictionary<Guid, int> crashes = [];
    readonly Profile profile;
    readonly BrowserSession session;
    readonly Action changed,
        unsafeTarget;
    readonly Action<int> selected;
    readonly Display target;
    bool placed,
        closing,
        restarting;
    int runtimeRestarts;
    public int? FocusSlot { get; private set; }

    public BrowserTile? At(int slot) => tiles.GetValueOrDefault(slot);

    internal bool MatchesTarget(IEnumerable<Display> displays) =>
        placed && !closing && target.Unique && displays.Contains(target);

    public Wall(
        Profile profile,
        Display target,
        BrowserSession session,
        Action changed,
        Action<int> selected,
        Action unsafeTarget
    )
    {
        this.profile = profile;
        this.target = target;
        this.session = session;
        this.changed = changed;
        this.selected = selected;
        this.unsafeTarget = unsafeTarget;
        Title = "Dynamic Desktop Console presentation";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = !target.Primary;
        Background = Brushes.Black;
        Content = canvas;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Closed += (_, _) =>
        {
            closing = true;
            placed = false;
            FocusSlot = null;
            foreach (int slot in tiles.Keys.ToArray())
                Remove(slot);
            canvas.Children.Clear();
            crashes.Clear();
            session.CloseDialogs();
            Diagnostics.Write("wall", "previous presentation cleared");
        };
    }

    public void Present()
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(handle).AddHook(Hook);
        Show(); // No web content until the monitor is positively matched and placement succeeds.
        // Cross-DPI monitor jumps (e.g. 125% laptop -> 300% 4K TV) fire WM_DPICHANGED on the first
        // SetWindowPos and rescale the window; placing a second time snaps exact physical bounds.
        Displays.Place(this, target.Area);
        Displays.Place(this, target.Area);
        if (!Displays.Read().Any(d => d == target) || !BoundsMatch(handle))
            throw new InvalidOperationException("Display changed during start.");
        placed = true;
        Sync();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect
    {
        public int X,
            Y,
            Right,
            Bottom;
    }

    [DllImport("user32")]
    static extern bool GetWindowRect(nint h, out NativeRect rect);

    [DllImport("user32")]
    static extern bool ShowWindow(nint h, int cmd);

    bool BoundsMatch(nint h) =>
        GetWindowRect(h, out var r)
        && new Bounds(r.X, r.Y, r.Right - r.X, r.Bottom - r.Y) == target.Area;

    [StructLayout(LayoutKind.Sequential)]
    struct WindowPosition
    {
        public nint Handle,
            After;
        public int X,
            Y,
            Width,
            Height;
        public uint Flags;
    }

    nint Hook(nint h, int msg, nint wp, nint lp, ref bool handled)
    {
        // Windows may move a top-level HWND before broadcasting WM_DISPLAYCHANGE.
        // Hide in the pending WINDOWPOS transaction before an unexpected move becomes visible.
        if (placed && !closing && msg == 0x46 && lp != 0)
        {
            var pos = Marshal.PtrToStructure<WindowPosition>(lp);
            var area = target.Area;
            bool moved = (pos.Flags & 2) == 0 && (pos.X != area.X || pos.Y != area.Y);
            bool resized =
                (pos.Flags & 1) == 0 && (pos.Width != area.Width || pos.Height != area.Height);
            if (moved || resized)
            {
                placed = false;
                pos.Flags = (pos.Flags | 0x80u | 3u) & ~0x40u;
                Marshal.StructureToPtr(pos, lp, false);
                Dispatcher.BeginInvoke(unsafeTarget);
            }
        }
        if (placed && !closing && (msg is 0x7e or 0x2e0 || msg == 0x47 && !BoundsMatch(h)))
        {
            placed = false;
            ShowWindow(h, 0);
            Dispatcher.BeginInvoke(unsafeTarget);
        }
        return 0;
    }

    public void Sync()
    {
        if (closing || !placed)
            return;
        foreach (int slot in tiles.Keys.ToArray())
        {
            var m = profile.Panels.FirstOrDefault(x => x.Slot == slot);
            if (m == null || m != tiles[slot].Model)
                Remove(slot);
        }
        if (FocusSlot is int f && !tiles.ContainsKey(f))
            FocusSlot = null;
        foreach (var p in profile.Panels.Where(x => x.Slot != null))
        {
            int slot = p.Slot!.Value;
            if (!tiles.ContainsKey(slot))
                Add(p);
            tiles[slot].Apply();
        }
        ArrangeTiles();
        changed();
    }

    void Add(Panel p)
    {
        int slot = p.Slot!.Value;
        var t = new BrowserTile(p, session,
            () => { if (!closing && placed) changed(); },
            () => { if (!closing && placed) selected(slot); }, Recover,
            () => profile.PerformanceMode,
            () => profile.RecycleHours,
            () => profile.RenderScalePercent);
        tiles.Add(slot, t);
        canvas.Children.Add(t.Surface);
        _ = t.Start();
    }

    void Remove(int slot)
    {
        var tile = tiles[slot];
        tiles.Remove(slot);
        try
        {
            tile.Dispose();
        }
        catch (Exception ex)
        {
            Diagnostics.Write("panel-dispose", ex.GetType().Name);
        }
        finally
        {
            canvas.Children.Remove(tile.Surface);
        }
    }

    void Recover(BrowserTile t, bool shared)
    {
        if (closing || !placed || restarting || t.Model.Slot is not int currentSlot
            || At(currentSlot) != t)
            return;
        if (shared)
        {
            if (runtimeRestarts++ >= 2)
                return;
            restarting = true;
            foreach (int slot in tiles.Keys.ToArray())
                Remove(slot);
            session.Reset();
            restarting = false;
            Sync();
        }
        else
        {
            int count = crashes.GetValueOrDefault(t.Model.Id);
            if (count >= 2)
                return;
            crashes[t.Model.Id] = count + 1;
            Remove(currentSlot);
            Sync();
        }
    }

    public void ManualRetry(int slot)
    {
        if (At(slot) is not { } tile)
            return;
        if (tile.Core == null || tile.State == "Crashed")
        {
            crashes.Remove(tile.Model.Id);
            Remove(slot);
            Sync();
        }
        else
            tile.Reload();
    }

    public int ReloadOthersToStartup(int exceptSlot)
    {
        int count = 0;
        foreach (var (slot, tile) in tiles.OrderBy(kv => kv.Key))
        {
            if (slot == exceptSlot)
                continue;
            tile.Go(tile.Model.StartupUrl);
            count++;
        }
        return count;
    }

    public void FocusPanel(int? slot)
    {
        FocusSlot =
            slot == FocusSlot || slot == null || !tiles.ContainsKey(slot.Value) ? null : slot;
        ArrangeTiles();
        changed();
    }

    void ArrangeTiles()
    {
        var bounds = target.Area with { X = 0, Y = 0 };
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var (slot, t) in tiles)
        {
            var b = FocusSlot == slot ? bounds : profile.Layout.Tile(bounds, slot);
            bool hidden = FocusSlot != null && FocusSlot != slot;
            t.Surface.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            t.SetOccluded(hidden);
            Canvas.SetLeft(t.Surface, b.X / dpi.DpiScaleX);
            Canvas.SetTop(t.Surface, b.Y / dpi.DpiScaleY);
            t.Surface.Width = b.Width / dpi.DpiScaleX;
            t.Surface.Height = b.Height / dpi.DpiScaleY;
        }
    }
}
