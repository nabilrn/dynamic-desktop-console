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
    int slot;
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
        Layouts.ItemsSource = GridSize.Presets;
        PreviewKeyDown += Shortcut;
        Loaded += (_, _) => Guard(Initialize);
        displayWatch.Tick += (_, _) => Guard(CheckDisplay);
        healthWatch.Tick += (_, _) => { if (wall != null) Status(); };
        Closed += (_, _) =>
        {
            ready = false;
            displayWatch.Stop();
            healthWatch.Stop();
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

    bool sessionNotifications;

    void Initialize()
    {
        ready = true;
        var hwnd = new WindowInteropHelper(this).Handle;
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

    void Say(string s) => Notice.Text = s;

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
                    : $"Operation failed ({e.GetType().Name}). Check local storage and runtime availability."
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
        Saved.ItemsSource = items.OrderBy(x => x.Name).ToList();
        Saved.SelectedItem = items.FirstOrDefault(x => x.Id == profile.Id);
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
        binding = false;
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
        if (Target == null)
            Say(
                "Choose an extended display. If none is available, use Win+P → Extend. A disconnected wall stays paused."
            );
        else if (paused)
            Say("Previous wall cleared. Target available. Choose Start / Resume wall.");
        if (paused && !locked && identifiers.Count == 0 && profile.AutoResume && Target is { Unique: true, Primary: false })
            Start();
    }

    void Describe()
    {
        if (Target is not { } d)
        {
            Dimensions.Text = "";
            return;
        }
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
    }

    void TestClick(object s, RoutedEventArgs e)
    {
        if (Target?.Primary == true && wall != null)
            Stop();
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
            Layouts.SelectedItem = GridSize.Suggest(d.Area, profile.Inches ?? d.Inches);
    }

    void ResetClick(object s, RoutedEventArgs e)
    {
        Layouts.SelectedItem = new GridSize(2, 2);
    }

    void LayoutChanged(object s, SelectionChangedEventArgs e)
    {
        if (binding || Layouts.SelectedItem is not GridSize g)
            return;
        if (
            wall != null
            && profile.Panels.Any(p => p.Slot >= g.Count)
            && !Confirm(
                "This grid deactivates live panels outside its bounds. Preserve their assignments and continue?"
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
        Draw();
        SelectSlot(slot);
        Describe();
    }

    void Draw()
    {
        Preview.Children.Clear();
        Preview.Columns = profile.Layout.Columns;
        Preview.Rows = profile.Layout.Rows;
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
        Status();
    }

    static System.Windows.Media.Brush HealthBrush(string health) => health switch
    {
        "Healthy" => System.Windows.Media.Brushes.SeaGreen,
        "Loading" => SystemColors.HotTrackBrush,
        "Retrying" or "Auth Required" => System.Windows.Media.Brushes.DarkOrange,
        "Failed" or "Timeout" or "Unavailable" => System.Windows.Media.Brushes.IndianRed,
        _ => SystemColors.GrayTextBrush,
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
        for (int i = 0; i < Preview.Children.Count; i++)
        {
            var t = wall?.At(i);
            var p = profile.Panels.FirstOrDefault(x => x.Slot == i);
            var btn = (Button)Preview.Children[i];
            string health = t?.Health ?? (p == null ? "Empty" : "Configured");
            var content = new StackPanel { Margin = new Thickness(0, 1, 0, 1) };
            var heading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            heading.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(4),
                Background = HealthBrush(health),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            heading.Children.Add(new TextBlock
            {
                Text = $"{i + 1}  {p?.Name ?? "Empty"}",
                FontWeight = i == slot ? FontWeights.Bold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (p != null)
                heading.Children.Add(new TextBlock
                {
                    Text = $"  {p.Zoom * 100:0.#}%",
                    FontSize = 10,
                    Foreground = SystemColors.GrayTextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            content.Children.Add(heading);
            content.Children.Add(new TextBlock
            {
                Text = health + (t?.LastHttpStatus is int code ? $" · HTTP {code}" : "")
                    + (t != null ? $" · {SuccessAge(t.LastSuccess)}" : "")
                    + (!string.IsNullOrWhiteSpace(p?.HealthProbeUrl) ? $" · probe {t?.ProbeHealth ?? "Waiting"}" : ""),
                FontSize = 11,
                Foreground = SystemColors.GrayTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            btn.Content = content;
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

    void LoadClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (Saved.SelectedItem is Choice c && ReadProfile(c.Id))
            {
                Bind();
                RefreshTargets();
                if (profile.Id == c.Id)
                    RememberProfile();
            }
        });

    void NewClick(object s, RoutedEventArgs e)
    {
        Stop();
        profile = new();
        slot = 0;
        Bind();
        RefreshTargets();
    }

    void DeleteClick(object s, RoutedEventArgs e) =>
        Guard(() =>
        {
            if (Saved.SelectedItem is Choice c && Confirm($"Delete {c.Name} and its backup?"))
            {
                store.Delete(c.Id);
                if (profile.Id == c.Id)
                    NewClick(s, e);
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
