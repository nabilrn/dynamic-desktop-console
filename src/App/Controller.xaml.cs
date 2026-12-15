using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace Ddc;

public partial class Controller : Window
{
    readonly ProfileStore store = new(Path.Combine(ConsoleApp.Root, "profiles"));
    string LastFile => Path.Combine(ConsoleApp.Root, "last-profile");
    readonly BrowserSession session;
    Profile profile = new();
    Display? Target => Targets.SelectedItem as Display;
    Wall? wall;
    readonly DispatcherTimer displayWatch = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer healthWatch = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer telemetryWatch = new() { Interval = TimeSpan.FromSeconds(5) };
    BrowserTelemetry? lastTelemetry;
    bool samplingTelemetry;
    int slot;
    string?[] tileSignatures = [];
    bool binding,
        locked,
        paused,
        ready;
    string runtime = "";
    Panel? Model => profile.Panels.FirstOrDefault(p => p.Slot == slot);
    BrowserTile? Tile => wall?.At(slot);
    BrowserTile? VisibleSelection => wall?.FocusSlot is int focused ? wall.At(focused) : Tile;

    record Choice(Guid Id, string Name)
    {
        public override string ToString() => Name;
    }

    public Controller()
    {
        InitializeComponent();
        session = new(this);
        BuildGridPills();
        PreviewKeyDown += Shortcut;
        StateChanged += (_, _) => UpdateWindowChromeState();
        Loaded += (_, _) => Guard(Initialize);
        displayWatch.Tick += (_, _) => Guard(CheckDisplay);
        healthWatch.Tick += (_, _) => { if (wall != null) Status(); };
        telemetryWatch.Tick += (_, _) => _ = RefreshTelemetryAsync();
        Closed += (_, _) =>
        {
            ready = false;
            displayWatch.Stop();
            healthWatch.Stop();
            telemetryWatch.Stop();
            Stop();
            foreach (var w in identifiers.ToArray())
                w.Close();
            UnregisterSessionNotification(new WindowInteropHelper(this).Handle);
        };
    }

    [DllImport("wtsapi32", EntryPoint = "WTSRegisterSessionNotification")]
    static extern bool RegisterSessionNotification(nint h, int flags);

    [DllImport("wtsapi32", EntryPoint = "WTSUnRegisterSessionNotification")]
    static extern bool UnregisterSessionNotification(nint h);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    bool sessionNotifications;

    void UpdateWindowChromeState()
    {
        bool maximized = WindowState == WindowState.Maximized;
        RootFrame.Margin = maximized ? new Thickness(8) : new Thickness(0);
        MaxRestoreGlyph.Data = System.Windows.Media.Geometry.Parse(
            maximized
                ? "M 2.5,0.5 H 9.5 V 7.5 M 0.5,2.5 H 7.5 V 9.5 H 0.5 Z"
                : "M 0.5,0.5 H 9.5 V 9.5 H 0.5 Z"
        );
    }

    void MinimizeClick(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void MaxRestoreClick(object s, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void CloseClick(object s, RoutedEventArgs e) => Close();

    void Initialize()
    {
        ready = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1, round = 2, borderBgr = 0x002A221F;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
        DwmSetWindowAttribute(hwnd, 34, ref borderBgr, sizeof(int));
        UpdateWindowChromeState();
        HwndSource.FromHwnd(hwnd).AddHook(Hook);
        sessionNotifications = RegisterSessionNotification(hwnd, 0);
        try
        {
            runtime = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException) { }
        Diagnostics.Write(
            "startup",
            $"{typeof(Controller).Assembly.GetName().Version} runtime {runtime}"
        );
        if (Displays.Read().FirstOrDefault(d => d.Primary) is { } primary)
        {
            double scale = primary.Dpi / 96.0;
            int width = Math.Min(primary.Area.Width, (int)Math.Ceiling(Width * scale));
            int height = Math.Min(primary.Area.Height, (int)Math.Ceiling(Height * scale));
            Displays.Place(
                this,
                new(
                    primary.Area.X + (primary.Area.Width - width) / 2,
                    primary.Area.Y + (primary.Area.Height - height) / 2,
                    width,
                    height
                )
            );
        }
        Profiles();
        if (
            File.Exists(LastFile)
            && Guid.TryParse(File.ReadAllText(LastFile), out var last)
            && store.List().Contains(last)
        )
            Guard(() => ReadProfile(last));
        Bind();
        RefreshTargets();
        if (runtime == "")
            Say(
                "Install the Microsoft Edge WebView2 Evergreen Runtime through your IT-approved channel, then restart."
            );
        displayWatch.Start();
        healthWatch.Start();
        telemetryWatch.Start();
        if (profile.AutoStart && Target is { Primary: false, Unique: true })
            Start();
    }

    nint Hook(nint h, int msg, nint wp, nint lp, ref bool handled)
    {
        if (msg == 0x2b1 && (wp == 7 || wp == 8))
        {
            locked = wp == 7;
            if (locked)
            {
                Pause();
                Say("Session locked. Presentation paused.");
            }
            else
                Dispatcher.BeginInvoke(() => Guard(RefreshTargets));
        }
        if (msg == 0x7e || msg == 0x219 || msg == 0x2e0)
        {
            if (
                wall != null
                && (
                    msg == 0x7e
                    || msg == 0x219 && Target is { } target && !Displays.Read().Contains(target)
                )
            )
                Pause();
            Dispatcher.BeginInvoke(() => Guard(RefreshTargets));
        }
        return 0;
    }

    void Say(string s, bool error = false)
    {
        Notice.Text = s;
        var dotBrush = error
            ? (TryFindResource("AccentRed") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.IndianRed)
            : (TryFindResource("AccentBlue") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DodgerBlue);
        NoticeDot.Background = dotBrush;
        Notice.Foreground = error
            ? (TryFindResource("AccentRed") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.IndianRed)
            : (TryFindResource("TextSecondary") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.LightGray);
    }

    void Guard(Action a)
    {
        try
        {
            a();
        }
        catch (Exception e)
        {
            Diagnostics.Write("controller-error", e.GetType().Name);
            Say(
                e is InvalidDataException or InvalidOperationException or FormatException
                    ? e.Message
                    : $"Operation failed ({e.GetType().Name}). Check local storage and runtime availability.",
                error: true
            );
        }
    }

    bool Confirm(string message) =>
        MessageBox.Show(
            this,
            message,
            "Dynamic Desktop Console",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question
        ) == MessageBoxResult.Yes;

    void BuildGridPills()
    {
        GridPills.Children.Clear();
        var style = TryFindResource("GridPillButton") as Style;
        foreach (var preset in GridSize.Presets)
        {
            var g = preset;
            var btn = new Button
            {
                Content = g.ToString(),
                Style = style,
                ToolTip = $"{g} grid ({g.Count} {(g.Count == 1 ? "panel" : "panels")})",
            };
            btn.Click += (_, _) => ApplyGrid(g);
            GridPills.Children.Add(btn);
        }
    }

    void UpdateGridPills()
    {
        for (int i = 0; i < GridPills.Children.Count && i < GridSize.Presets.Length; i++)
        {
            if (GridPills.Children[i] is Button b)
                b.Tag = GridSize.Presets[i].Equals(profile.Layout) ? "Active" : null;
        }
    }

    void Profiles()
    {
        var items = new List<Choice>();
        foreach (var id in store.List())
        {
            try
            {
                items.Add(new(id, store.Load(id).Name));
            }
            catch (Exception)
            {
                items.Add(new(id, "Unreadable · " + id.ToString("N")[..8]));
            }
        }
        var sorted = items.OrderBy(x => x.Name).ToList();
        SavedList.Children.Clear();
        SavedEmptyText.Visibility = sorted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var ghostStyle = TryFindResource("GhostButton") as Style;
        var iconStyle = TryFindResource("IconButton") as Style;
        var activeBg = TryFindResource("SurfaceElevated") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DimGray;
        var primaryFg = TryFindResource("TextPrimary") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.White;
        var mutedFg = TryFindResource("TextMuted") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;
        foreach (var item in sorted)
        {
            var choice = item;
            bool isCurrent = choice.Id == profile.Id;
            var row = new Grid { Margin = new Thickness(0, 0, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var loadBtn = new Button
            {
                Content = choice.Name,
                Style = ghostStyle,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(9, 5, 6, 5),
                MinHeight = 28,
                Margin = new Thickness(0),
                FontSize = 12,
                ToolTip = "Load " + choice.Name,
            };
            if (isCurrent)
            {
                loadBtn.Background = activeBg;
                loadBtn.Foreground = primaryFg;
                loadBtn.FontWeight = FontWeights.Medium;
            }
            loadBtn.Click += (_, _) => LoadProfile(choice);
            Grid.SetColumn(loadBtn, 0);
            row.Children.Add(loadBtn);

            var delBtn = new Button
            {
                Style = iconStyle,
                Width = 24,
                Height = 24,
                MinHeight = 24,
                Foreground = mutedFg,
                ToolTip = "Delete " + choice.Name,
                Content = new System.Windows.Shapes.Path
                {
                    Width = 9,
                    Height = 9,
                    Stretch = System.Windows.Media.Stretch.Uniform,
                    Data = System.Windows.Media.Geometry.Parse("M 1,1 L 9,9 M 9,1 L 1,9"),
                    Stroke = mutedFg,
                    StrokeThickness = 1.3,
                    StrokeStartLineCap = System.Windows.Media.PenLineCap.Round,
                },
            };
            delBtn.Click += (_, _) => DeleteProfile(choice);
            Grid.SetColumn(delBtn, 1);
            row.Children.Add(delBtn);

            SavedList.Children.Add(row);
        }
        UpdateControlStates();
    }

    bool ReadProfile(Guid id)
    {
        Profile next;
        try
        {
            next = store.Load(id);
        }
        catch (Exception)
        {
            if (
                !Confirm(
                    "Cannot read this profile. Open its last-known-good backup as a new copy? The original will be preserved."
                )
            )
                return false;
            next = store.Load(id, true);
            next.Id = Guid.NewGuid();
            next.Name += " (recovered)";
        }
        Stop();
        profile = next;
        slot = 0;
        return true;
    }

    void Bind()
    {
        binding = true;
        ProfileName.Text = profile.Name;
        Diagonal.Text = profile.Inches?.ToString() ?? "";
        AutoStart.IsChecked = profile.AutoStart;
        AutoResume.IsChecked = profile.AutoResume;
        PerformanceModeCheck.IsChecked = profile.PerformanceMode;
        SelectRenderScaleOption(profile.RenderScalePercent);
        SelectRecycleOption(profile.RecycleHours);
        binding = false;
        UpdateGridPills();
        Draw();
        SelectSlot(slot);
    }

    // Fallback when a docking station or display driver misses a topology notification.
    void CheckDisplay()
    {
        if (!ready || locked || identifiers.Count != 0 || (wall == null && !paused))
            return;
        var displays = Displays.Read();
        var match = displays.SingleOrDefault(d => d.Unique && d.Id == profile.Target);
        if (wall != null && !wall.MatchesTarget(displays))
        {
            Pause();
            RefreshTargets();
        }
        else if (match != Target)
            RefreshTargets();
    }

    void RefreshTargets()
    {
        if (!ready)
            return;
        var displays = Displays.Read();
        if (wall != null && !wall.MatchesTarget(displays))
            Pause();
        binding = true;
        Targets.ItemsSource = displays;
        Targets.SelectedItem = displays.SingleOrDefault(d => d.Unique && d.Id == profile.Target);
        binding = false;
        Diagnostics.Write(
            "displays",
            string.Join(
                " ",
                displays.Select(d =>
                    $"{d.Area.Width}x{d.Area.Height}@{d.Dpi} primary={d.Primary} unique={d.Unique}"
                )
            )
        );
        Describe();
        UpdateControlStates();
        if (Target == null)
            Say("Select a display or allow primary display to start.");
        else if (paused)
            Say("Display ready — click Start wall to resume.");
        if (paused && !locked && identifiers.Count == 0 && profile.AutoResume && Target is { Unique: true, Primary: false })
            Start();
    }

    void Describe()
    {
        if (Target is not { } d)
        {
            Dimensions.Text = "";
            Dimensions.Visibility = Visibility.Collapsed;
            return;
        }
        Dimensions.Visibility = Visibility.Visible;
        var b = profile.Layout.Tile(d.Area, 0);
        var inches = profile.Inches ?? d.Inches;
        Dimensions.Text =
            $"{profile.Layout} grid · first tile {b.Width} × {b.Height} physical px · size {inches?.ToString("0.#") ?? "unknown"} in · suggested {GridSize.Suggest(d.Area, inches)}"
            + (b.Width < 1280 || b.Height < 720 ? " · below recommended 1280 × 720" : "");
    }

    void TargetChanged(object s, SelectionChangedEventArgs e)
    {
        if (binding || !ready)
            return;
        Stop();
        profile.Target = Target?.Unique == true ? Target.Id : null;
        Describe();
        UpdateControlStates();
    }

    void TestClick(object s, RoutedEventArgs e)
    {
        if (Target?.Primary == true && wall != null)
            Stop();
        UpdateControlStates();
    }

    void PerformanceModeClick(object s, RoutedEventArgs e)
    {
        profile.PerformanceMode = PerformanceModeCheck.IsChecked == true;
        wall?.Sync();
        _ = RefreshTelemetryAsync();
        Say(profile.PerformanceMode
            ? "High-FPS mode enabled (pixel cap, reduced motion, low RAM & BelowNormal priority)."
            : "High-FPS mode disabled.");
    }

    void SelectRenderScaleOption(int percent)
    {
        foreach (ComboBoxItem item in RenderScaleBox.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out int v) && v == percent)
            {
                RenderScaleBox.SelectedItem = item;
                return;
            }
        }
        RenderScaleBox.SelectedIndex = 0;
    }

    int SelectedRenderScale() =>
        RenderScaleBox.SelectedItem is ComboBoxItem item
        && int.TryParse(item.Tag?.ToString(), out int pct)
            ? pct
            : 100;

    void RenderScaleChanged(object s, SelectionChangedEventArgs e)
    {
        if (binding || !ready)
            return;
        profile.RenderScalePercent = SelectedRenderScale();
        wall?.Sync();
        Say(profile.RenderScalePercent < 100
            ? $"Render scale set to {profile.RenderScalePercent}% (1280×720 sharpness floor active)."
            : "Render scale set to 100% (native sharpness).");
    }

    void SelectRecycleOption(int hours)
    {
        foreach (ComboBoxItem item in RecycleHoursBox.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out int v) && v == hours)
            {
                RecycleHoursBox.SelectedItem = item;
                return;
            }
        }
        RecycleHoursBox.SelectedIndex = 0;
    }

    int SelectedRecycleHours() =>
        RecycleHoursBox.SelectedItem is ComboBoxItem item
        && int.TryParse(item.Tag?.ToString(), out int hours)
            ? hours
            : 0;

    void RecycleHoursChanged(object s, SelectionChangedEventArgs e)
    {
        if (binding || !ready)
            return;
        profile.RecycleHours = SelectedRecycleHours();
        wall?.Sync();
        Say(profile.RecycleHours > 0
            ? $"Staggered auto-recycle set to every {profile.RecycleHours}h."
            : "Auto-recycle disabled.");
    }

    async Task RefreshTelemetryAsync()
    {
        if (!ready || samplingTelemetry)
            return;
        if (wall == null)
        {
            lastTelemetry = null;
            PerfReadout.Text = "WebView2: idle";
            return;
        }
        samplingTelemetry = true;
        try
        {
            var sample = await session.SampleTelemetryAsync(profile.PerformanceMode);
            if (!ready || wall == null)
                return;
            lastTelemetry = sample;
            if (sample is { } t)
            {
                PerfReadout.Text = $"WebView2: {t.Renderers} {(t.Renderers == 1 ? "renderer" : "renderers")} · {t.MemoryMb} MB";
                WallStateText.Text = $"Live · {t.MemoryMb} MB";
                WallStatePill.ToolTip = $"{t.Renderers} renderer processes · {t.Processes} total WebView2 processes · {t.MemoryMb} MB RAM";
            }
        }
        finally
        {
            samplingTelemetry = false;
        }
    }

    void ApplyOnEnter(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        ApplyClick(s, e);
    }

    void FieldEdited(object s, TextChangedEventArgs e)
    {
        if (!binding && ready)
            UpdateDirtyState();
    }

    void FieldSelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (!binding && ready)
            UpdateDirtyState();
    }

    void RenderingModeChanged(object s, SelectionChangedEventArgs e)
    {
        UpdateControlStates();
        if (!binding && ready)
            UpdateDirtyState();
    }

    void AddressKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        GoClick(s, e);
    }

    void UpdateDirtyState()
    {
        if (!ready)
            return;
        var m = Model;
        var viewport = m?.Viewport ?? new();
        bool dirty = m == null
            ? !string.IsNullOrWhiteSpace(PanelName.Text)
                || !string.IsNullOrWhiteSpace(Startup.Text)
                || !string.IsNullOrWhiteSpace(HealthProbe.Text)
            : PanelName.Text.Trim() != m.Name
                || Startup.Text.Trim() != m.StartupUrl
                || HealthProbe.Text.Trim() != m.HealthProbeUrl
                || HealthProbeInterval.Text.Trim() != m.HealthProbeIntervalSeconds.ToString()
                || Interval.Text.Trim() != m.RefreshSeconds.ToString()
                || RenderingMode.SelectedIndex != (int)viewport.Mode
                || !string.Equals(Resolution.Text.Trim(), $"{viewport.Width}x{viewport.Height}", StringComparison.OrdinalIgnoreCase)
                || Fit.SelectedIndex != (int)viewport.Fit;
        DirtyBadge.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateControlStates()
    {
        if (!ready)
            return;
        var target = Target;
        bool targetReady = target is { Unique: true } d && (!d.Primary || TestPrimary.IsChecked == true);
        bool live = wall != null;
        bool assigned = Model != null;
        bool liveTile = Tile != null;
        bool virtualDesktop = RenderingMode.SelectedIndex == (int)ViewportMode.VirtualDesktop;

        TargetPlaceholder.Visibility = target == null ? Visibility.Visible : Visibility.Collapsed;

        StartButton.IsEnabled = !live && targetReady && !locked && identifiers.Count == 0;
        StopButton.IsEnabled = live;
        RestoreButton.IsEnabled = wall?.FocusSlot != null;
        ExitWebsiteButton.IsEnabled = VisibleSelection?.WebsiteFullscreen == true;

        SuggestButton.IsEnabled = target != null;
        ClearButton.IsEnabled = assigned;
        DuplicateButton.IsEnabled = assigned && FindEmptySlot() != null;

        Resolution.IsEnabled = virtualDesktop;
        Fit.IsEnabled = virtualDesktop;

        Address.IsEnabled = liveTile;
        GoButton.IsEnabled = liveTile;
        BackButton.IsEnabled = Tile?.Core?.CanGoBack == true;
        ForwardButton.IsEnabled = Tile?.Core?.CanGoForward == true;
        ReloadButton.IsEnabled = liveTile;
        StopLoadingButton.IsEnabled = liveTile;
        AuthButton.IsEnabled = liveTile;
        SyncSessionButton.IsEnabled = live && profile.Panels.Count(p => p.Slot != null) > 1;
        CleanButton.IsEnabled = assigned;
        FocusButton.IsEnabled = liveTile;

        LiveBrowserHint.Text = liveTile ? "Live" : "Standby";
        LiveBrowserHint.Foreground = liveTile
            ? (TryFindResource("AccentLive") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.LimeGreen)
            : (TryFindResource("TextMuted") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray);
        LiveBrowserHint.Visibility = Visibility.Visible;

        HeaderBreadcrumb.Text = profile.Name;
        StageTitle.Text = target is { } td
            ? $"{profile.Layout} Wall · {td.Name}"
            : $"{profile.Layout} Wall";
        WallStateText.Text = live
            ? (lastTelemetry is { } tm ? $"Live · {tm.MemoryMb} MB" : "Live")
            : (paused ? "Paused" : "Standby");
        if (!live)
        {
            lastTelemetry = null;
            PerfReadout.Text = "WebView2: idle";
            WallStatePill.ToolTip = null;
        }
        WallStateDot.Background = live
            ? (TryFindResource("AccentLive") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.LimeGreen)
            : paused
                ? (TryFindResource("AccentAmber") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Goldenrod)
                : (TryFindResource("TextMuted") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray);
    }

    void RefreshClick(object s, RoutedEventArgs e) => Guard(RefreshTargets);

    void SetSize(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            profile.Inches = string.IsNullOrWhiteSpace(Diagonal.Text) ? null : ParseSize();
            Describe();
        });

    double ParseSize() =>
        double.TryParse(Diagonal.Text, out var n) && double.IsFinite(n) && n > 0 && n <= 1000
            ? n
            : throw new FormatException("Enter a diagonal greater than zero, up to 1000 inches.");

    void SuggestClick(object s, RoutedEventArgs e)
    {
        if (Target is { } d)
            ApplyGrid(GridSize.Suggest(d.Area, profile.Inches ?? d.Inches));
    }

    void ApplyGrid(GridSize g)
    {
        if (binding || g.Equals(profile.Layout))
            return;
        if (
            wall != null
            && profile.Panels.Any(p => p.Slot >= g.Count)
            && !Confirm(
                "This grid deactivates live panels outside its bounds. Preserve their assignments and continue?"
            )
        )
            return;
        profile.Resize(g);
        slot = Math.Min(slot, g.Count - 1);
        wall?.Sync();
        UpdateGridPills();
        Draw();
        SelectSlot(slot);
        Describe();
    }

    void Draw()
    {
        Preview.Children.Clear();
        Preview.Columns = profile.Layout.Columns;
        Preview.Rows = profile.Layout.Rows;
        tileSignatures = new string?[profile.Layout.Count];
        for (int i = 0; i < profile.Layout.Count; i++)
        {
            int n = i;
            var btn = new Button();
            btn.Click += (_, _) => SelectSlot(n);
            Preview.Children.Add(btn);
        }
        Status();
    }

    void SelectSlot(int n)
    {
        slot = n;
        bool previous = binding;
        binding = true;
        try
        {
            PanelTitle.Text = $"Panel {n + 1}";
            PanelName.Text = Model?.Name ?? "";
            Startup.Text = Model?.StartupUrl ?? "";
            HealthProbe.Text = Model?.HealthProbeUrl ?? "";
            HealthProbeInterval.Text = (Model?.HealthProbeIntervalSeconds ?? 30).ToString();
            Zoom.Text = ((Model?.Zoom ?? 1) * 100).ToString("0.#");
            var viewport = Model?.Viewport ?? new();
            RenderingMode.SelectedIndex = (int)viewport.Mode;
            Resolution.Text = $"{viewport.Width}x{viewport.Height}";
            Fit.SelectedIndex = (int)viewport.Fit;
            Interval.Text = (Model?.RefreshSeconds ?? 0).ToString();
            Address.Text = Tile?.CurrentAddress ?? Model?.StartupUrl ?? "";
        }
        finally
        {
            binding = previous;
        }
        Status();
        UpdateDirtyState();
    }

    static System.Windows.Media.Brush HealthBrush(string health) => health switch
    {
        "Healthy" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x22, 0xC5, 0x5E)),
        "Loading" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x82, 0xF6)),
        "Retrying" or "Auth Required" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B)),
        "Failed" or "Timeout" or "Unavailable" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44)),
        "Configured" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x94, 0x9B, 0xA8)),
        _ => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4B, 0x52, 0x63)),
    };

    internal static string SuccessAge(DateTime? timestamp, DateTime? now = null)
    {
        if (timestamp == null)
            return "—";
        var elapsed = (now ?? DateTime.UtcNow) - DateTime.SpecifyKind(timestamp.Value, DateTimeKind.Utc);
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;
        if (elapsed.TotalDays >= 1)
            return $"{(int)elapsed.TotalDays}d ago";
        if (elapsed.TotalHours >= 1)
            return $"{(int)elapsed.TotalHours}h ago";
        if (elapsed.TotalMinutes >= 1)
            return $"{(int)elapsed.TotalMinutes}m ago";
        return $"{Math.Max(0, (int)elapsed.TotalSeconds)}s ago";
    }

    void Status()
    {
        if (tileSignatures.Length != Preview.Children.Count)
            tileSignatures = new string?[Preview.Children.Count];
        for (int i = 0; i < Preview.Children.Count; i++)
        {
            var t = wall?.At(i);
            var p = profile.Panels.FirstOrDefault(x => x.Slot == i);
            var btn = (Button)Preview.Children[i];
            string health = t?.Health ?? (p == null ? "Empty" : "Configured");
            string age = t != null ? SuccessAge(t.LastSuccess) : "";
            string sig = $"{i == slot}|{p?.Name}|{p?.StartupUrl}|{p?.Zoom:0.###}|{p?.HealthProbeUrl}|{t?.CurrentAddress}|{health}|{t?.LastHttpStatus}|{age}|{t?.ProbeHealth}";
            if (tileSignatures[i] == sig)
                continue;
            tileSignatures[i] = sig;
            var primaryBrush =
                TryFindResource("TextPrimary") as System.Windows.Media.Brush
                ?? System.Windows.Media.Brushes.White;
            var secondaryBrush =
                TryFindResource("TextSecondary") as System.Windows.Media.Brush
                ?? System.Windows.Media.Brushes.LightGray;
            var mutedBrush =
                TryFindResource("TextMuted") as System.Windows.Media.Brush
                ?? System.Windows.Media.Brushes.Gray;
            var pillBg =
                TryFindResource("SurfaceElevated") as System.Windows.Media.Brush
                ?? System.Windows.Media.Brushes.DimGray;
            var pillBorder =
                TryFindResource("BorderSubtle") as System.Windows.Media.Brush
                ?? System.Windows.Media.Brushes.Gray;
            var monoFont =
                TryFindResource("FontMono") as System.Windows.Media.FontFamily
                ?? new System.Windows.Media.FontFamily("Consolas");

            var tileGrid = new Grid();
            tileGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            tileGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            tileGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            if (p == null)
            {
                // Zen empty tile: quiet slot number top-left + subtle centered "+"
                var slotNum = new TextBlock
                {
                    Text = $"{i + 1:00}",
                    FontFamily = monoFont,
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = i == slot ? secondaryBrush : mutedBrush,
                };
                Grid.SetRow(slotNum, 0);
                tileGrid.Children.Add(slotNum);

                var plus = new System.Windows.Shapes.Path
                {
                    Width = 18,
                    Height = 18,
                    Data = System.Windows.Media.Geometry.Parse("M 9,2 V 16 M 2,9 H 16"),
                    Stroke = i == slot ? secondaryBrush : mutedBrush,
                    StrokeThickness = 1.4,
                    StrokeStartLineCap = System.Windows.Media.PenLineCap.Round,
                    StrokeEndLineCap = System.Windows.Media.PenLineCap.Round,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetRow(plus, 1);
                tileGrid.Children.Add(plus);
            }
            else
            {
                // Top row: 01 Name ............ 100%
                var topBar = new DockPanel { LastChildFill = true };
                var zoomText = new TextBlock
                {
                    Text = $"{p.Zoom * 100:0.#}%",
                    FontFamily = monoFont,
                    FontSize = 10.5,
                    FontWeight = FontWeights.Normal,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                };
                DockPanel.SetDock(zoomText, Dock.Right);
                topBar.Children.Add(zoomText);

                var idText = new TextBlock
                {
                    Text = $"{i + 1:00}",
                    FontFamily = monoFont,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = secondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                };
                DockPanel.SetDock(idText, Dock.Left);
                topBar.Children.Add(idText);

                topBar.Children.Add(new TextBlock
                {
                    Text = p.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = primaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                Grid.SetRow(topBar, 0);
                tileGrid.Children.Add(topBar);

                string displayUrl = t?.CurrentAddress ?? p.StartupUrl;
                if (Uri.TryCreate(displayUrl, UriKind.Absolute, out var parsedUri))
                    displayUrl = parsedUri.Host + (parsedUri.AbsolutePath.Length > 1 ? parsedUri.AbsolutePath : "");
                var urlBlock = new TextBlock
                {
                    Text = displayUrl,
                    FontFamily = monoFont,
                    FontSize = 11,
                    FontWeight = FontWeights.Normal,
                    Foreground = mutedBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetRow(urlBlock, 1);
                tileGrid.Children.Add(urlBlock);

                var footer = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                footer.Children.Add(new Border
                {
                    Width = 7,
                    Height = 7,
                    CornerRadius = new CornerRadius(4),
                    Background = HealthBrush(health),
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                footer.Children.Add(new TextBlock
                {
                    Text = health
                        + (t?.LastHttpStatus is int code ? $" · {code}" : "")
                        + (t != null ? $" · {SuccessAge(t.LastSuccess)}" : ""),
                    FontSize = 11,
                    FontWeight = FontWeights.Normal,
                    Foreground = secondaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                Grid.SetRow(footer, 2);
                tileGrid.Children.Add(footer);
            }

            btn.Content = tileGrid;
            btn.ToolTip = t == null
                ? p?.StartupUrl
                : $"{t.CurrentAddress ?? p?.StartupUrl}\nNavigation health: {t.Health}\nLast top-level HTTP response: {t.LastHttpStatus?.ToString() ?? "—"}\nLast successful navigation: {t.LastSuccess?.ToLocalTime().ToString("g") ?? "—"} ({SuccessAge(t.LastSuccess)})\nEndpoint probe: {t.ProbeHealth}; HTTP {t.LastProbeHttpStatus?.ToString() ?? "—"}; {t.LastProbeLatencyMs?.ToString() ?? "—"} ms; {SuccessAge(t.LastProbe)}\nDashboard data freshness: not measured";
            btn.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
                $"{i + 1} {p?.Name ?? "Empty"}; {health}; {(t?.LastHttpStatus is int previewHttpCode ? $"HTTP {previewHttpCode}" : "no HTTP status")}; endpoint probe {t?.ProbeHealth ?? "Disabled"}");
            btn.FontWeight = i == slot ? FontWeights.Bold : FontWeights.Normal;
        }
        var healthOrder = new[] { "Healthy", "Loading", "Retrying", "Auth Required", "Failed", "Stopped", "Configured" };
        var healthSummary = profile.Panels
            .Where(p => p.Slot is int panelSlot && panelSlot >= 0 && panelSlot < profile.Layout.Count)
            .GroupBy(p => wall?.At(p.Slot!.Value)?.Health ?? "Configured")
            .OrderBy(g => Array.IndexOf(healthOrder, g.Key))
            .Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}")
            .ToArray();
        WallHealthSummary.Text = healthSummary.Length == 0
            ? "No panels configured"
            : string.Join(" · ", healthSummary);
        var activeHealths = profile.Panels
            .Where(p => p.Slot is int panelSlot && panelSlot >= 0 && panelSlot < profile.Layout.Count)
            .Select(p => wall?.At(p.Slot!.Value)?.Health ?? "Configured")
            .ToArray();
        string worstHealth = activeHealths.Contains("Failed") ? "Failed"
            : activeHealths.Contains("Retrying") || activeHealths.Contains("Auth Required") ? "Retrying"
            : activeHealths.Contains("Loading") ? "Loading"
            : activeHealths.Contains("Healthy") ? "Healthy"
            : activeHealths.Length > 0 ? "Configured" : "Empty";
        SummaryDot.Background = HealthBrush(worstHealth);

        PanelStatus.ToolTip = Tile?.CurrentAddress;
        PanelStatus.Text =
            $"{(Model?.Clean == false ? "Normal" : "Segment fullscreen")} · {(wall?.FocusSlot == slot ? "Display focus" : "Grid")}"
            + (
                Tile is { } t1
                    ? $" · {t1.Health}"
                        + (t1.LastHttpStatus is int selectedHttpCode ? $" · HTTP {selectedHttpCode}" : "")
                        + $" · last success {SuccessAge(t1.LastSuccess)}"
                        + $" · endpoint probe {t1.ProbeHealth}"
                        + (t1.LastProbeHttpStatus is int probeCode ? $" HTTP {probeCode}" : "")
                        + (t1.LastProbeLatencyMs is long probeMs ? $" {probeMs}ms" : "")
                    : ""
            );
        UpdateControlStates();
    }

    void ApplyClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (!Urls.Startup(Startup.Text.Trim()))
                throw new FormatException(
                    "Enter an HTTP(S) startup URL without credentials, authorization codes or token parameters."
                );
            if (
                !double.TryParse(Zoom.Text, out double z)
                || !double.IsFinite(z)
                || z is < 50 or > 200
            )
                throw new FormatException("Zoom must be between 50 and 200 percent.");
            if (
                !int.TryParse(Interval.Text, out int interval)
                || interval < 0
                || interval is > 0 and < 60
            )
                throw new FormatException("Use 0 for manual reload or 60 seconds or longer.");
            string probeUrl = HealthProbe.Text.Trim();
            if (probeUrl.Length > 0 && !Urls.Startup(probeUrl))
                throw new FormatException("Health probe URL must be HTTP(S) without credentials or token parameters.");
            if (!int.TryParse(HealthProbeInterval.Text, out int probeInterval)
                || probeInterval is < 15 or > 3600)
                throw new FormatException("Health probe interval must be 15–3600 seconds.");
            var dimensions = Resolution.Text.ToLowerInvariant().Replace('×', 'x').Split('x');
            if (
                dimensions.Length != 2
                || !int.TryParse(dimensions[0], out var width)
                || !int.TryParse(dimensions[1], out var height)
            )
                throw new FormatException("Enter a logical desktop resolution such as 1920x1080.");
            var viewport = new DesktopViewport
            {
                Mode = (ViewportMode)RenderingMode.SelectedIndex,
                Width = width,
                Height = height,
                Fit = (ViewportFit)Fit.SelectedIndex,
            };
            viewport.Validate();
            var p = Model ?? new Panel { Home = slot, Slot = slot };
            bool navigate = Model != null && p.StartupUrl != Startup.Text.Trim();
            p.Name = PanelName.Text.Trim();
            if (p.Name == "")
                p.Name = $"Panel {slot + 1}";
            p.StartupUrl = Startup.Text.Trim();
            p.Viewport = viewport;
            p.Zoom = z / 100;
            p.RefreshSeconds = interval;
            p.HealthProbeUrl = probeUrl;
            p.HealthProbeIntervalSeconds = probeInterval;
            if (Model == null)
                profile.Panels.Add(p);
            wall?.Sync();
            if (navigate)
                Tile?.Go(p.StartupUrl);
            SelectSlot(slot);
            Say("Assignment applied. Save profile to keep changes.");
        });

    int? FindEmptySlot()
    {
        for (int i = 0; i < profile.Layout.Count; i++)
        {
            if (profile.Panels.All(p => p.Slot != i))
                return i;
        }
        return null;
    }

    void DuplicatePanelClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (Model is not { } src)
                return;
            if (FindEmptySlot() is not int dest)
                throw new InvalidOperationException("No empty slot available in this grid. Switch to a larger grid first.");
            string url = Tile?.CurrentAddress is { Length: > 0 } liveUrl && Urls.Startup(liveUrl)
                ? liveUrl
                : src.StartupUrl;
            var copy = new Panel
            {
                Home = dest,
                Slot = dest,
                Name = $"{src.Name} ({dest + 1})",
                StartupUrl = url,
                Zoom = src.Zoom,
                Viewport = src.Viewport with { },
                Clean = src.Clean,
                RefreshSeconds = src.RefreshSeconds,
                HealthProbeUrl = src.HealthProbeUrl,
                HealthProbeIntervalSeconds = src.HealthProbeIntervalSeconds,
            };
            profile.Panels.Add(copy);
            wall?.Sync();
            SelectSlot(dest);
            Say($"Duplicated to Panel {dest + 1} (shares active login session).");
        });

    void SyncSessionClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (wall == null)
                return;
            int reloaded = wall.ReloadOthersToStartup(slot);
            Say(reloaded > 0
                ? $"Synced session: reloaded {reloaded} other {(reloaded == 1 ? "panel" : "panels")} to startup URL."
                : "No other active panels to sync.");
        });

    void ClearClick(object s, RoutedEventArgs e)
    {
        if (Model is { } p && Confirm("Clear this panel assignment?"))
        {
            profile.Panels.Remove(p);
            wall?.Sync();
            SelectSlot(slot);
        }
    }

    void GoClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (!Urls.Web(Address.Text))
                throw new FormatException("Enter an HTTP(S) address without user information.");
            Tile?.Go(Address.Text);
        });

    void BackClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (Tile?.Core is { CanGoBack: true } c)
                c.GoBack();
        });

    void ForwardClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (Tile?.Core is { CanGoForward: true } c)
                c.GoForward();
        });

    void ReloadClick(object s, RoutedEventArgs e) => Guard(() => wall?.ManualRetry(slot));

    void StopLoadingClick(object s, RoutedEventArgs e) => Guard(() => Tile?.Stop());

    void AuthClick(object s, RoutedEventArgs e)
    {
        Tile?.MarkAuth();
        Say(
            "Sign in directly in the panel. If your provider blocks embedded browsers, ask your identity administrator about supported clients."
        );
    }

    void CleanClick(object s, RoutedEventArgs e)
    {
        if (Model != null)
        {
            Model.Clean = !Model.Clean;
            Tile?.Apply();
            Status();
        }
    }

    void FocusClick(object s, RoutedEventArgs e) => wall?.FocusPanel(slot);

    void RestoreClick(object s, RoutedEventArgs e) => wall?.FocusPanel(null);

    async void ExitWebsiteClick(object s, RoutedEventArgs e)
    {
        try
        {
            if (VisibleSelection is { } tile)
                await tile.ExitWebsite();
        }
        catch (Exception ex)
        {
            Say("Fullscreen exit failed: " + ex.GetType().Name);
        }
    }

    void SetPanelZoom(double percent)
    {
        if (!double.IsFinite(percent) || percent is < 50 or > 200)
            throw new FormatException("Zoom must be between 50 and 200 percent.");
        if (Model is not { } model)
        {
            Zoom.Text = percent.ToString("0.#");
            Say("Zoom will be used when you apply this new panel assignment.");
            return;
        }
        model.Zoom = percent / 100;
        Tile?.Apply();
        Zoom.Text = percent.ToString("0.#");
        Status();
        Say($"Panel {slot + 1} zoom: {percent:0.#}%. Save profile to keep changes.");
    }

    void StepZoom(double delta)
    {
        var current = Model?.Zoom * 100
            ?? (double.TryParse(Zoom.Text, out var value) && double.IsFinite(value)
                ? value : 100);
        SetPanelZoom(Math.Clamp(Math.Round(current + delta, 1), 50, 200));
    }

    void ZoomOutClick(object s, RoutedEventArgs e) => Guard(() => StepZoom(-10));

    void ZoomInClick(object s, RoutedEventArgs e) => Guard(() => StepZoom(10));

    void ApplyZoomClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (!double.TryParse(Zoom.Text, out var percent))
                throw new FormatException("Enter a zoom percentage between 50 and 200.");
            SetPanelZoom(percent);
        });

    void ZoomKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        ApplyZoomClick(s, e);
    }

    void ZoomClick(object s, RoutedEventArgs e) => Guard(() => SetPanelZoom(100));

    void Shortcut(object s, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        Action? a = (e.Key, ctrl) switch
        {
            (Key.F11, false) => () => CleanClick(this, e),
            (Key.F11, true) => () => FocusClick(this, e),
            (Key.F5, false) or (Key.R, true) => () => ReloadClick(this, e),
            (Key.D0, true) => () => ZoomClick(this, e),
            (Key.L, true) => () =>
            {
                Activate();
                Address.Focus();
                Address.SelectAll();
            },
            (Key.Escape, false) => () =>
            {
                if (VisibleSelection?.WebsiteFullscreen == true)
                    ExitWebsiteClick(this, e);
                else if (wall?.FocusSlot != null)
                    RestoreClick(this, e);
                else if (Model?.Clean == true)
                    CleanClick(this, e);
            },
            _ => null,
        };
        if (a == null || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Control))
            return;
        e.Handled = true;
        if (!e.IsRepeat)
            Dispatcher.BeginInvoke(() => Guard(a));
    }

    void StartClick(object s, RoutedEventArgs e) => Guard(Start);

    void Start()
    {
        if (wall != null || locked || identifiers.Count != 0)
            return;
        if (!sessionNotifications)
            throw new InvalidOperationException(
                "Session lock notifications unavailable. Restart in an interactive Windows session."
            );
        if (runtime == "")
            throw new InvalidOperationException(
                "Install the Microsoft Edge WebView2 Evergreen Runtime and restart."
            );
        var d = Target;
        if (
            d == null
            || !d.Unique
            || !Displays.Read().Contains(d)
            || (d.Primary && TestPrimary.IsChecked != true)
        )
            throw new InvalidOperationException(
                "Select a uniquely identified extended display, or explicitly enable primary-display testing."
            );
        profile.Validate();
        paused = false;
        Wall? w = null;
        w = new Wall(profile, d, session, Status, SelectSlot, () =>
        {
            if (wall == w)
            {
                Pause();
                Guard(RefreshTargets);
            }
        });
        wall = w;
        w.PreviewKeyDown += Shortcut;
        w.Closed += (_, _) =>
        {
            if (wall == w)
                wall = null;
            Status();
        };
        try
        {
            w.Present();
            Say("Presenting on " + d.Name + ".");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    void Stop()
    {
        paused = false;
        var w = wall;
        wall = null;
        w?.Close();
        Status();
    }

    void Pause()
    {
        if (wall != null)
        {
            Stop();
            paused = true;
        }
    }

    void StopClick(object s, RoutedEventArgs e)
    {
        Stop();
        Say("Wall stopped.");
    }

    readonly List<Window> identifiers = [];

    async void IdentifyClick(object s, RoutedEventArgs e)
    {
        if (identifiers.Count != 0)
            return;
        Pause();
        try
        {
            foreach (var d in Displays.Read())
            {
                var w = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Topmost = true,
                    Background = System.Windows.Media.Brushes.Black,
                    Content = new TextBlock
                    {
                        Text = d.ToString(),
                        Foreground = System.Windows.Media.Brushes.White,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 26,
                        Margin = new Thickness(16),
                    },
                };
                identifiers.Add(w);
                w.Show();
                Displays.Place(w, d.Area);
            }
            await Task.Delay(2200);
        }
        catch (Exception ex)
        {
            Say("Identify failed: " + ex.GetType().Name);
        }
        finally
        {
            foreach (var w in identifiers.ToArray())
                w.Close();
            identifiers.Clear();
            if (paused)
                Say("Identification complete. Choose Start / Resume wall.");
        }
    }

    void Save(bool copy)
    {
        if (string.IsNullOrWhiteSpace(ProfileName.Text))
            throw new FormatException("Enter a profile name.");
        profile.Name = ProfileName.Text.Trim();
        profile.AutoResume = AutoResume.IsChecked == true;
        profile.AutoStart = AutoStart.IsChecked == true;
        profile.PerformanceMode = PerformanceModeCheck.IsChecked == true;
        profile.RenderScalePercent = SelectedRenderScale();
        profile.RecycleHours = SelectedRecycleHours();
        profile.Inches = string.IsNullOrWhiteSpace(Diagonal.Text) ? null : ParseSize();
        var old = profile.Id;
        if (copy)
            profile.Id = Guid.NewGuid();
        try
        {
            store.Save(profile);
        }
        catch
        {
            profile.Id = old;
            throw;
        }
        RememberProfile();
        Profiles();
        Say("Saved " + profile.Name + ".");
    }

    void RememberProfile()
    {
        var temp = LastFile + ".tmp";
        try
        {
            File.WriteAllText(temp, profile.Id.ToString());
            File.Move(temp, LastFile, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    void SaveClick(object s, RoutedEventArgs e) => Guard(() => Save(false));

    void CopyClick(object s, RoutedEventArgs e) => Guard(() => Save(true));

    void LoadProfile(Choice c) =>
        Guard(() =>
        {
            if (ReadProfile(c.Id))
            {
                Bind();
                RefreshTargets();
                if (profile.Id == c.Id)
                    RememberProfile();
                Profiles();
            }
        });

    void NewClick(object s, RoutedEventArgs e)
    {
        Stop();
        profile = new();
        slot = 0;
        Bind();
        RefreshTargets();
        Profiles();
    }

    void DeleteProfile(Choice c) =>
        Guard(() =>
        {
            if (Confirm($"Delete {c.Name} and its backup?"))
            {
                store.Delete(c.Id);
                if (profile.Id == c.Id)
                    NewClick(this, new RoutedEventArgs());
                Profiles();
            }
        });

    void ConnectionClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            var tile = Tile;
            var address = string.IsNullOrWhiteSpace(Address.Text)
                ? Model?.StartupUrl
                : Address.Text;
            new TraceWindow(this, tile, tile?.Core, $"DDC {tile?.Model.Viewport.Mode}", () =>
                address
            ).ShowDialog();
        });

    void ExportClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            var dlg = new SaveFileDialog
            {
                FileName = "DDC-diagnostics.zip",
                Filter = "ZIP archive|*.zip",
            };
            if (dlg.ShowDialog(this) == true)
            {
                using var stream = File.Create(dlg.FileName);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
                foreach (var file in Directory.GetFiles(Diagnostics.DirectoryPath, "*.jsonl"))
                    zip.CreateEntryFromFile(file, Path.GetFileName(file));
                Say("Diagnostics exported. Review the local archive before sharing.");
            }
        });

    async void ClearDataClick(object s, RoutedEventArgs e)
    {
        if (
            !Confirm(
                "Stop the wall and clear all shared browser data? All dashboard sessions may sign out."
            )
        )
            return;
        Stop();
        IsEnabled = false;
        var v = new WebView2();
        var w = new Window
        {
            Owner = this,
            Width = 1,
            Height = 1,
            Opacity = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
            Content = v,
        };
        try
        {
            w.Show();
            await v.EnsureCoreWebView2Async(await session.Environment());
            await v.CoreWebView2.Profile.ClearBrowsingDataAsync();
            Say("Shared browser data cleared.");
        }
        catch (Exception ex)
        {
            Say("Browser data clearing failed: " + ex.GetType().Name);
        }
        finally
        {
            v.Dispose();
            w.Close();
            IsEnabled = true;
        }
    }
}
