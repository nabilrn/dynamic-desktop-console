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
using MahApps.Metro.IconPacks;

namespace Ddc;

public partial class Controller : Window
{
    readonly ProfileStore store = new(Path.Combine(ConsoleApp.Root, "profiles"));
    string LastFile => Path.Combine(ConsoleApp.Root, "last-profile");
    readonly BrowserSession session;
    readonly PreviewSnapshotter snapshotter;
    Profile profile = new();
    Display? Target => Targets.SelectedItem as Display;
    Wall? wall;
    readonly DispatcherTimer displayWatch = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer healthWatch = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer telemetryWatch = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly DispatcherTimer previewWatch = new() { Interval = TimeSpan.FromSeconds(2) };
    BrowserTelemetry? lastTelemetry;
    bool samplingTelemetry;
    bool livePreviewEnabled = true;
    bool samplingPreview;
    bool refreshSpinning;
    int previewCursor;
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
        snapshotter = new(session, () => Dispatcher.BeginInvoke(() =>
        {
            if (!ready)
                return;
            SyncRefreshSpin(snapshotter?.IsBusy == true);
            tileSignatures = new string?[Preview.Children.Count];
            Status();
        }));
        Layouts.ItemsSource = GridSize.Presets;
        PreviewKeyDown += Shortcut;
        StateChanged += (_, _) => UpdateWindowChromeState();
        Loaded += (_, _) => Guard(Initialize);
        displayWatch.Tick += (_, _) => Guard(CheckDisplay);
        healthWatch.Tick += (_, _) => { if (wall != null) Status(); };
        telemetryWatch.Tick += (_, _) => _ = RefreshTelemetryAsync();
        previewWatch.Tick += (_, _) => _ = RefreshNextPreviewAsync();
        Closed += (_, _) =>
        {
            ready = false;
            displayWatch.Stop();
            healthWatch.Stop();
            telemetryWatch.Stop();
            previewWatch.Stop();
            snapshotter.Cancel();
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
        MaxRestoreIcon.Kind = maximized ? PackIconLucideKind.Copy : PackIconLucideKind.Square;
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
        if (
            File.Exists(LastFile)
            && Guid.TryParse(File.ReadAllText(LastFile), out var last)
            && store.List().Contains(last)
        )
            Guard(() => ReadProfile(last));
        Profiles();
        Bind();
        RefreshTargets();
        if (runtime == "")
            Say(
                "Install the Microsoft Edge WebView2 Evergreen Runtime through your IT-approved channel, then restart."
            );
        displayWatch.Start();
        healthWatch.Start();
        telemetryWatch.Start();
        previewWatch.Start();
        if (profile.AutoStart && Target is { Primary: false, Unique: true })
            Start();
        else
            ScheduleStandbyPreviews();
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
        Notice.Visibility = string.IsNullOrEmpty(s) ? Visibility.Collapsed : Visibility.Visible;
        Notice.Foreground = error
            ? (TryFindResource("AccentRed") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.IndianRed)
            : (TryFindResource("TextMuted") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray);
    }

    void SyncRefreshSpin(bool busy)
    {
        if (busy)
        {
            if (refreshSpinning)
                return;
            refreshSpinning = true;
            RefreshButton.Tag = "Active";
            var anim = new System.Windows.Media.Animation.DoubleAnimation(
                0,
                360,
                TimeSpan.FromMilliseconds(850)
            )
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            };
            RefreshSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, anim);
        }
        else if (refreshSpinning)
        {
            refreshSpinning = false;
            RefreshButton.Tag = null;
            RefreshSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
            RefreshSpin.Angle = 0;
        }
    }

    void PulseRefreshSpin()
    {
        if (refreshSpinning)
            return;
        var anim = new System.Windows.Media.Animation.DoubleAnimation(
            0,
            360,
            TimeSpan.FromMilliseconds(480)
        )
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
            },
        };
        anim.Completed += (_, _) =>
        {
            if (!refreshSpinning)
            {
                RefreshSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
                RefreshSpin.Angle = 0;
            }
        };
        RefreshSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, anim);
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

    bool Confirm(
        string message,
        string title = "Confirm action",
        string confirmLabel = "Confirm",
        bool destructive = false
    ) =>
        StudioDialog.Confirm(
            this,
            title,
            message,
            confirmLabel: confirmLabel,
            cancelLabel: "Cancel",
            destructive: destructive,
            icon: destructive ? PackIconLucideKind.Trash2 : PackIconLucideKind.CircleAlert
        );

    bool showingSettings;

    void ToggleSidebarClick(object s, RoutedEventArgs e)
    {
        bool visible = LeftSidebar.Visibility == Visibility.Visible;
        LeftSidebar.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        SidebarCol.Width = visible ? new GridLength(0) : new GridLength(220);
        Dispatcher.BeginInvoke(UpdateMonitorAspect, DispatcherPriority.Loaded);
    }

    void ShowDrawer(bool settings)
    {
        showingSettings = settings;
        RightDrawer.Visibility = Visibility.Visible;
        PanelDrawerView.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsDrawerView.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        DrawerTitle.Text = settings ? "Settings" : $"Panel {slot + 1}";
        PanelStatus.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        InspectorToggleBtn.Tag = !settings ? "Active" : null;
        SettingsNavBtn.Tag = settings ? "Active" : null;
        if (!settings)
            UpdateDirtyState();
        Dispatcher.BeginInvoke(UpdateMonitorAspect, DispatcherPriority.Loaded);
    }

    void CloseDrawerClick(object s, RoutedEventArgs e)
    {
        RightDrawer.Visibility = Visibility.Collapsed;
        InspectorToggleBtn.Tag = null;
        SettingsNavBtn.Tag = null;
        Dispatcher.BeginInvoke(UpdateMonitorAspect, DispatcherPriority.Loaded);
    }

    void ToggleInspectorClick(object s, RoutedEventArgs e)
    {
        if (RightDrawer.Visibility == Visibility.Visible && !showingSettings)
            CloseDrawerClick(s, e);
        else
            ShowDrawer(settings: false);
    }

    void OpenSettingsClick(object s, RoutedEventArgs e)
    {
        if (RightDrawer.Visibility == Visibility.Visible && showingSettings)
            CloseDrawerClick(s, e);
        else
            ShowDrawer(settings: true);
    }

    void MonitorStageSizeChanged(object s, SizeChangedEventArgs e) => UpdateMonitorAspect();

    void UpdateMonitorAspect()
    {
        if (MonitorStage.ActualWidth <= 60 || MonitorStage.ActualHeight <= 90)
            return;
        double aspect = Target is { Area.Width: > 0, Area.Height: > 0 } d
            ? d.Area.Width / (double)d.Area.Height
            : 16.0 / 9.0;
        aspect = Math.Clamp(aspect, 1.1, 3.6);
        double availW = Math.Max(320, MonitorStage.ActualWidth - 56);
        double availH = Math.Max(200, MonitorStage.ActualHeight - 64);
        double w = availW;
        double h = w / aspect;
        if (h > availH)
        {
            h = availH;
            w = h * aspect;
        }
        MonitorBezel.Width = Math.Floor(w);
        MonitorBezel.Height = Math.Floor(h);
        MonitorHeader.Width = MonitorBezel.Width;
    }

    void ScheduleStandbyPreviews(bool forceRefresh = false)
    {
        if (!ready || !livePreviewEnabled || wall != null || runtime == "")
            return;
        var targets = profile.Panels
            .Where(p => p.Slot is int s && s >= 0 && s < profile.Layout.Count && !string.IsNullOrWhiteSpace(p.StartupUrl))
            .OrderBy(p => p.Slot)
            .Select(p => (p.StartupUrl, p.Zoom))
            .ToArray();
        snapshotter.Refresh(targets, forceRefresh);
    }

    void LivePreviewToggleClick(object s, RoutedEventArgs e)
    {
        livePreviewEnabled = !livePreviewEnabled;
        LivePreviewToggle.Tag = livePreviewEnabled ? "Active" : null;
        LivePreviewIcon.Kind = livePreviewEnabled
            ? PackIconLucideKind.Eye
            : PackIconLucideKind.EyeOff;
        LivePreviewToggle.ToolTip = livePreviewEnabled ? "Hide web previews" : "Show web previews";
        tileSignatures = new string?[Preview.Children.Count];
        if (!livePreviewEnabled)
        {
            snapshotter.Cancel();
            SyncRefreshSpin(false);
        }
        Status();
        if (livePreviewEnabled)
        {
            if (wall != null)
                _ = RefreshNextPreviewAsync();
            else
                ScheduleStandbyPreviews(forceRefresh: true);
        }
    }

    async Task RefreshNextPreviewAsync()
    {
        if (
            !ready
            || !livePreviewEnabled
            || samplingPreview
            || wall == null
            || !IsVisible
            || WindowState == WindowState.Minimized
        )
            return;
        int count = profile.Layout.Count;
        if (count <= 0)
            return;
        BrowserTile? targetTile = null;
        int chosen = -1;
        for (int step = 0; step < count; step++)
        {
            int idx = (previewCursor + step) % count;
            if (wall.At(idx) is { Core: not null } candidate && (wall.FocusSlot == null || wall.FocusSlot == idx))
            {
                targetTile = candidate;
                chosen = idx;
                previewCursor = (idx + 1) % count;
                break;
            }
        }
        if (targetTile == null || chosen < 0)
            return;
        samplingPreview = true;
        try
        {
            if (await targetTile.CaptureThumbnailAsync(560) && ready && wall != null)
            {
                if (targetTile.Thumbnail is { } liveBmp)
                    snapshotter.StoreLive(targetTile.Model.StartupUrl, targetTile.Model.Zoom, liveBmp, targetTile.LastThumbnailBytes);
                if (chosen < tileSignatures.Length)
                    tileSignatures[chosen] = null;
                Status();
            }
        }
        finally
        {
            samplingPreview = false;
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
        var activeBg = TryFindResource("SurfaceBg") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.DimGray;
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
                Padding = new Thickness(10, 6, 6, 6),
                MinHeight = 30,
                FontSize = 12.5,
                ToolTip = "Load " + choice.Name,
            };
            if (isCurrent)
            {
                loadBtn.Background = activeBg;
                loadBtn.Foreground = primaryFg;
                loadBtn.FontWeight = FontWeights.Normal;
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
                Content = new PackIconLucide
                {
                    Kind = PackIconLucideKind.X,
                    Width = 12,
                    Height = 12,
                    Foreground = mutedFg,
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
        Layouts.SelectedItem = profile.Layout;
        ProfileName.Text = profile.Name;
        Diagonal.Text = profile.Inches?.ToString() ?? "";
        AutoStart.IsChecked = profile.AutoStart;
        AutoResume.IsChecked = profile.AutoResume;
        PerformanceModeCheck.IsChecked = profile.PerformanceMode;
        SelectRenderScaleOption(profile.RenderScalePercent);
        SelectRecycleOption(profile.RecycleHours);
        binding = false;
        Draw();
        SelectSlot(slot);
        ScheduleStandbyPreviews();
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
        if (binding || !ready)
            return;
        if (Target?.Primary == true && wall != null)
            Stop();
        UpdateControlStates();
    }

    void PerformanceModeClick(object s, RoutedEventArgs e)
    {
        if (binding || !ready)
            return;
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
                PerfReadout.Text = $"WebView2: {t.Renderers} {(t.Renderers == 1 ? "renderer" : "renderers")}, {t.MemoryMb} MB";
                WallStateText.Text = $"Live  {t.MemoryMb} MB";
                StatusPill.ToolTip = $"{t.Renderers} renderer processes, {t.Processes} total WebView2 processes, {t.MemoryMb} MB RAM";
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
        if (!showingSettings)
            DrawerTitle.Text = dirty ? $"Panel {slot + 1} *" : $"Panel {slot + 1}";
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
        StartButton.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        StopButton.IsEnabled = live;
        StopButton.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.IsEnabled = wall?.FocusSlot != null;
        RestoreButton.Visibility = wall?.FocusSlot != null ? Visibility.Visible : Visibility.Collapsed;
        ExitWebsiteButton.IsEnabled = VisibleSelection?.WebsiteFullscreen == true;
        ExitWebsiteButton.Visibility = VisibleSelection?.WebsiteFullscreen == true ? Visibility.Visible : Visibility.Collapsed;

        SuggestButton.IsEnabled = target != null;
        ClearButton.IsEnabled = assigned;
        DuplicateButton.IsEnabled = assigned && FindEmptySlot() != null;
        UpdateMonitorAspect();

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
            ? $"{profile.Layout}  —  {td.Name} ({td.Area.Width}×{td.Area.Height})"
            : $"{profile.Layout}";
        WallStateText.Text = live
            ? (lastTelemetry is { } tm ? $"Live  {tm.MemoryMb} MB" : "Live")
            : (paused ? "Paused" : "Standby");
        if (!live)
        {
            lastTelemetry = null;
            PerfReadout.Text = "WebView2: idle";
            StatusPill.ToolTip = null;
        }
        WallStateText.Foreground = live
            ? (TryFindResource("AccentLive") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.LimeGreen)
            : paused
                ? (TryFindResource("AccentAmber") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Goldenrod)
                : (TryFindResource("TextMuted") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray);
    }

    void RefreshClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            RefreshTargets();
            if (wall == null && livePreviewEnabled)
                ScheduleStandbyPreviews(forceRefresh: true);
            else if (wall != null && livePreviewEnabled)
                _ = RefreshNextPreviewAsync();
            if (!snapshotter.IsBusy)
                PulseRefreshSpin();
        });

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

    void LayoutComboChanged(object s, SelectionChangedEventArgs e)
    {
        if (binding || !ready || Layouts.SelectedItem is not GridSize g)
            return;
        ApplyGrid(g);
    }

    void ApplyGrid(GridSize g)
    {
        if (binding || g.Equals(profile.Layout))
            return;
        if (
            wall != null
            && profile.Panels.Any(p => p.Slot >= g.Count)
            && !Confirm(
                "This grid deactivates live panels outside its bounds. Preserve their assignments and continue?",
                "Change grid layout",
                "Continue"
            )
        )
        {
            binding = true;
            Layouts.SelectedItem = profile.Layout;
            binding = false;
            return;
        }
        profile.Resize(g);
        slot = Math.Min(slot, g.Count - 1);
        wall?.Sync();
        binding = true;
        Layouts.SelectedItem = profile.Layout;
        binding = false;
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
            btn.Click += (_, _) =>
            {
                SelectSlot(n);
                ShowDrawer(settings: false);
            };
            btn.MouseDoubleClick += (_, _) =>
            {
                if (wall != null && wall.At(n) != null)
                    wall.FocusPanel(n);
            };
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
            if (!showingSettings)
                DrawerTitle.Text = $"Panel {n + 1}";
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
            System.Windows.Media.Imaging.BitmapSource? thumb = livePreviewEnabled
                ? ((System.Windows.Media.Imaging.BitmapSource?)t?.Thumbnail ?? (p != null ? snapshotter.TryGet(p.StartupUrl, p.Zoom) : null))
                : null;
            bool loadingPreview = livePreviewEnabled && wall == null && p != null && thumb == null && snapshotter.IsCapturing(p.StartupUrl, p.Zoom);
            bool focused = wall?.FocusSlot == i;
            string sig = $"{i == slot}|{focused}|{p?.Name}|{p?.StartupUrl}|{p?.Zoom:0.###}|{p?.HealthProbeUrl}|{t?.CurrentAddress}|{health}|{t?.LastHttpStatus}|{age}|{t?.ProbeHealth}|{loadingPreview}|{thumb?.GetHashCode()}";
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

            if (p == null)
            {
                var emptyGrid = new Grid { Margin = new Thickness(10, 8, 10, 8) };
                emptyGrid.Children.Add(new TextBlock
                {
                    Text = $"{i + 1:00}",
                    FontSize = 11,
                    FontWeight = FontWeights.Normal,
                    Foreground = i == slot ? secondaryBrush : mutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                });
                emptyGrid.Children.Add(new PackIconLucide
                {
                    Kind = PackIconLucideKind.Plus,
                    Width = 18,
                    Height = 18,
                    Foreground = i == slot ? secondaryBrush : mutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                btn.Content = emptyGrid;
            }
            else if (thumb != null)
            {
                // LIVE DASHBOARD THUMBNAIL PREVIEW + Broadcast Scrim HUD
                var liveGrid = new Grid();
                var img = new Image
                {
                    Source = thumb,
                    Stretch = System.Windows.Media.Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(img, System.Windows.Media.BitmapScalingMode.HighQuality);
                liveGrid.Children.Add(img);

                if (focused)
                {
                    liveGrid.Children.Add(new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(7),
                        Width = 22,
                        Height = 22,
                        CornerRadius = new CornerRadius(6),
                        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xB8, 0x09, 0x09, 0x0C)),
                        ToolTip = "Focused on display",
                        Child = new PackIconLucide
                        {
                            Kind = PackIconLucideKind.Maximize2,
                            Width = 11,
                            Height = 11,
                            Foreground = System.Windows.Media.Brushes.White,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    });
                }

                var scrim = new Border
                {
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Padding = new Thickness(9, 18, 9, 6),
                    Background = new System.Windows.Media.LinearGradientBrush(
                        System.Windows.Media.Color.FromArgb(0x00, 0x07, 0x08, 0x0B),
                        System.Windows.Media.Color.FromArgb(0xE0, 0x07, 0x08, 0x0B),
                        90
                    ),
                };
                var hud = new DockPanel { LastChildFill = true };
                var zoomBadge = new TextBlock
                {
                    Text = $"{p.Zoom * 100:0.#}%",
                    FontSize = 10.5,
                    FontWeight = FontWeights.Normal,
                    Foreground = secondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                };
                DockPanel.SetDock(zoomBadge, Dock.Right);
                hud.Children.Add(zoomBadge);

                var leftHud = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                leftHud.Children.Add(new TextBlock
                {
                    Text = $"{i + 1:00}",
                    FontSize = 11,
                    FontWeight = FontWeights.Normal,
                    Foreground = secondaryBrush,
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                leftHud.Children.Add(new TextBlock
                {
                    Text = p.Name,
                    FontSize = 11.5,
                    FontWeight = FontWeights.Normal,
                    Foreground = System.Windows.Media.Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                hud.Children.Add(leftHud);
                scrim.Child = hud;
                liveGrid.Children.Add(scrim);
                btn.Content = liveGrid;
            }
            else
            {
                // Standby / Loading tile
                var tileGrid = new Grid { Margin = new Thickness(12, 10, 12, 10) };
                tileGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                tileGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                tileGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var topBar = new DockPanel { LastChildFill = true };
                var zoomText = new TextBlock
                {
                    Text = $"{p.Zoom * 100:0.#}%",
                    FontSize = 11,
                    FontWeight = FontWeights.Normal,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0),
                };
                DockPanel.SetDock(zoomText, Dock.Right);
                topBar.Children.Add(zoomText);

                var idText = new TextBlock
                {
                    Text = $"{i + 1:00}",
                    FontSize = 11,
                    FontWeight = FontWeights.Normal,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 7, 0),
                };
                DockPanel.SetDock(idText, Dock.Left);
                topBar.Children.Add(idText);

                topBar.Children.Add(new TextBlock
                {
                    Text = p.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeights.Normal,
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
                    FontSize = 11.5,
                    FontWeight = FontWeights.Normal,
                    Foreground = mutedBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetRow(urlBlock, 1);
                tileGrid.Children.Add(urlBlock);

                if (loadingPreview)
                {
                    var spin = new System.Windows.Media.RotateTransform(0);
                    var loader = new PackIconLucide
                    {
                        Kind = PackIconLucideKind.LoaderCircle,
                        Width = 12,
                        Height = 12,
                        Foreground = mutedBrush,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                        RenderTransform = spin,
                    };
                    spin.BeginAnimation(
                        System.Windows.Media.RotateTransform.AngleProperty,
                        new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
                        {
                            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                        }
                    );
                    Grid.SetRow(loader, 2);
                    tileGrid.Children.Add(loader);
                }
                else
                {
                    string footerLabel = health
                        + (t?.LastHttpStatus is int code ? $"  {code}" : "")
                        + (t != null ? $"  {age}" : "");
                    var footerText = new TextBlock
                    {
                        Text = footerLabel,
                        FontSize = 11,
                        FontWeight = FontWeights.Normal,
                        Foreground = t != null && health is "Failed" or "Retrying" or "Auth Required"
                            ? HealthBrush(health)
                            : mutedBrush,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetRow(footerText, 2);
                    tileGrid.Children.Add(footerText);
                }
                btn.Content = tileGrid;
            }
            btn.ToolTip = t == null
                ? p?.StartupUrl
                : $"{t.CurrentAddress ?? p?.StartupUrl}\nNavigation health: {t.Health}\nLast top-level HTTP response: {t.LastHttpStatus?.ToString() ?? "—"}\nLast successful navigation: {t.LastSuccess?.ToLocalTime().ToString("g") ?? "—"} ({SuccessAge(t.LastSuccess)})\nEndpoint probe: {t.ProbeHealth}; HTTP {t.LastProbeHttpStatus?.ToString() ?? "—"}; {t.LastProbeLatencyMs?.ToString() ?? "—"} ms; {SuccessAge(t.LastProbe)}\nDashboard data freshness: not measured";
            btn.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
                $"{i + 1} {p?.Name ?? "Empty"}; {health}; {(t?.LastHttpStatus is int previewHttpCode ? $"HTTP {previewHttpCode}" : "no HTTP status")}; endpoint probe {t?.ProbeHealth ?? "Disabled"}");
            btn.Tag = i == slot ? "Selected" : null;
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
            : string.Join(", ", healthSummary);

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
            snapshotter.Invalidate(p.StartupUrl, p.Zoom);
            SelectSlot(slot);
            ScheduleStandbyPreviews();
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
        if (Model is { } p && Confirm("Clear this panel assignment?", "Clear panel", "Clear", destructive: true))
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
        snapshotter.Cancel();
        SyncRefreshSpin(false);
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
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x07, 0x07, 0x08)),
                    FontFamily = TryFindResource("FontUI") as System.Windows.Media.FontFamily ?? FontFamily,
                    Content = new Grid
                    {
                        Children =
                        {
                            new Border
                            {
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center,
                                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x15, 0x15, 0x1A)),
                                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x2E)),
                                BorderThickness = new Thickness(1),
                                CornerRadius = new CornerRadius(14),
                                Padding = new Thickness(32, 22, 32, 22),
                                Child = new TextBlock
                                {
                                    Text = d.ToString(),
                                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF4, 0xF5)),
                                    TextWrapping = TextWrapping.Wrap,
                                    FontSize = 24,
                                    FontWeight = FontWeights.Normal,
                                    TextAlignment = TextAlignment.Center,
                                },
                            },
                        },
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
            if (Confirm($"Delete {c.Name} and its backup?", "Delete layout", "Delete", destructive: true))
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
                "Stop the wall and clear all shared browser data? All dashboard sessions may sign out.",
                "Clear browser data",
                "Clear data",
                destructive: true
            )
        )
            return;
        Stop();
        snapshotter.ClearAll();
        SyncRefreshSpin(false);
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
