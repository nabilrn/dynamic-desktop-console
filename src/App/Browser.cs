using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Ddc;

internal sealed class BrowserSession(Window owner, string? dataDirectory = null)
{
    Task<CoreWebView2Environment>? environment;
    readonly HashSet<Window> dialogs = [];
    int generation;
    public readonly SemaphoreSlim Startup = new(2);

    public Task<CoreWebView2Environment> Environment()
    {
        if (environment is null || environment.IsFaulted)
            environment = CoreWebView2Environment.CreateAsync(
                null,
                dataDirectory ?? Path.Combine(ConsoleApp.Root, "webview2")
            );
        return environment;
    }

    public void CloseDialogs()
    {
        generation++;
        foreach (var w in dialogs.ToArray())
            w.Close();
    }

    public void Reset()
    {
        CloseDialogs();
        environment = null;
    }

    public void Secure(CoreWebView2 core, bool allowPopup, Func<NetworkTrace?>? capture = null)
    {
        var s = core.Settings;
        s.AreHostObjectsAllowed = false;
        s.IsWebMessageEnabled = false;
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        core.PermissionRequested += (_, e) =>
        {
            // App decisions are scoped to this request. Writing a denial into the shared
            // identity would also affect future sessions and stock WebView2 comparisons.
            e.SavesInProfile = false;
            e.State = CoreWebView2PermissionState.Deny;
            if (capture?.Invoke() is { } trace)
                trace.Add(
                    $"permission kind={e.PermissionKind} decision={e.State} persist=false origin={trace.Address(e.Uri)}"
                );
        };
        core.DownloadStarting += (_, e) =>
        {
            if (capture?.Invoke() is { } trace)
                trace.Add("host blocked download " + trace.Address(e.DownloadOperation.Uri));
            e.Cancel = true;
            e.Handled = true;
        };
        core.LaunchingExternalUriScheme += (_, e) =>
        {
            capture?.Invoke()?.Add("host blocked external protocol");
            e.Cancel = true;
        };
        core.ServerCertificateErrorDetected += (_, e) =>
        {
            capture?.Invoke()?.Add($"certificate failure={e.ErrorStatus} decision=cancel");
            e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
        };
        core.NavigationStarting += (_, e) =>
        {
            if (!Urls.Web(e.Uri))
            {
                capture
                    ?.Invoke()
                    ?.Add(
                        $"navigation {e.NavigationId} host canceled: URI scheme or user information policy"
                    );
                e.Cancel = true;
            }
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!allowPopup || !e.IsUserInitiated || !Urls.Web(e.Uri))
                return;
            int requestGeneration = generation;
            var deferral = e.GetDeferral();
            owner.Dispatcher.BeginInvoke(async () =>
            {
                Window? popup = null;
                try
                {
                    if (
                        requestGeneration != generation
                        || !owner.IsVisible
                        || MessageBox.Show(
                            owner,
                            $"Allow this sign-in window from {new Uri(e.Uri).GetLeftPart(UriPartial.Authority)}?",
                            "Browser sign-in",
                            MessageBoxButton.YesNo
                        ) != MessageBoxResult.Yes
                    )
                        return;
                    if (requestGeneration != generation)
                        return;
                    var view = new WebView2 { AllowExternalDrop = false };
                    popup = new Window
                    {
                        Owner = owner,
                        Title = "Dashboard sign-in",
                        Width = 720,
                        Height = 640,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Content = view,
                    };
                    var w = popup;
                    dialogs.Add(w);
                    w.Closed += (_, _) =>
                    {
                        dialogs.Remove(w);
                        view.Dispose();
                    };
                    w.Show();
                    await view.EnsureCoreWebView2Async(await Environment());
                    if (!dialogs.Contains(w))
                        return;
                    Secure(view.CoreWebView2, false);
                    view.CoreWebView2.SourceChanged += (_, _) =>
                    {
                        if (Uri.TryCreate(view.CoreWebView2.Source, UriKind.Absolute, out var u))
                            w.Title = "Dashboard sign-in · " + u.Host;
                    };
                    view.CoreWebView2.WindowCloseRequested += (_, _) => w.Close();
                    e.NewWindow = view.CoreWebView2;
                }
                catch (Exception ex)
                {
                    popup?.Close();
                    Diagnostics.Write("popup-failure", ex.GetType().Name);
                }
                finally
                {
                    deferral.Complete();
                }
            });
        };
    }
}

internal sealed class BrowserTile : IDisposable
{
    public Panel Model { get; }
    public DockPanel Surface { get; } = new();
    readonly WebView2 view = new() { AllowExternalDrop = false };

    sealed class ViewportCanvas : Canvas
    {
        public event Action? ScaleChanged;

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            ScaleChanged?.Invoke();
        }
    }

    readonly ViewportCanvas viewportHost = new()
    {
        ClipToBounds = true,
        Background = Brushes.Black,
    };
    internal WebView2 View => view;
    Task viewportUpdate = Task.CompletedTask;
    bool viewportDirty;
    bool metricsReady;
    string? appliedMetrics;

    // Size events may arrive while Chromium is acknowledging a previous emulation command.
    // A single dispatcher-owned writer always finishes with the newest desired geometry.
    Task UpdateViewport()
    {
        viewportDirty = true;
        if (viewportUpdate.IsCompleted)
            viewportUpdate = DrainViewport();
        return viewportUpdate;
    }

    async Task DrainViewport()
    {
        while (viewportDirty && !dead)
        {
            viewportDirty = false;
            var spec = Model.Viewport;
            var dpi = VisualTreeHelper.GetDpi(viewportHost);
            double factor = spec.Scale(
                viewportHost.ActualWidth * dpi.DpiScaleX,
                viewportHost.ActualHeight * dpi.DpiScaleY
            );
            // Chromium accepts compositor magnification up to 10; keep margins and input in sync.
            factor = Math.Min(factor, 10 * dpi.DpiScaleX);
            bool desktop = spec.Mode == ViewportMode.VirtualDesktop;
            view.Width = desktop ? spec.Width * factor / dpi.DpiScaleX : viewportHost.ActualWidth;
            view.Height = desktop
                ? spec.Height * factor / dpi.DpiScaleY
                : viewportHost.ActualHeight;
            Canvas.SetLeft(view, (viewportHost.ActualWidth - view.Width) / 2);
            Canvas.SetTop(view, (viewportHost.ActualHeight - view.Height) / 2);
            if (!metricsReady || Core is not { } core)
                continue;
            string? metrics = desktop
                ? JsonSerializer.Serialize(
                    new
                    {
                        width = spec.Width,
                        height = spec.Height,
                        screenWidth = spec.Width,
                        screenHeight = spec.Height,
                        positionX = 0,
                        positionY = 0,
                        deviceScaleFactor = 1,
                        mobile = false,
                        scale = factor > 0 ? factor / dpi.DpiScaleX : 1,
                        dontSetVisibleSize = true,
                    }
                )
                : null;
            if (metrics == appliedMetrics)
                continue;
            if (metrics == null)
                await core.CallDevToolsProtocolMethodAsync(
                    "Emulation.clearDeviceMetricsOverride",
                    "{}"
                );
            else
                await core.CallDevToolsProtocolMethodAsync(
                    "Emulation.setDeviceMetricsOverride",
                    metrics
                );
            appliedMetrics = metrics;
        }
    }

    async void RefreshViewport()
    {
        try
        {
            await UpdateViewport();
        }
        catch (Exception ex)
        {
            if (!dead)
                Set("Navigation Failed", "Viewport configuration: " + ex.GetType().Name);
        }
    }

    readonly StackPanel chrome = new()
    {
        Orientation = Orientation.Horizontal,
        Background = System.Windows.SystemColors.ControlBrush,
    };
    readonly Button title = new();
    readonly TextBlock error = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12),
        Foreground = System.Windows.Media.Brushes.White,
        Visibility = Visibility.Collapsed,
    };
    readonly BrowserSession session;
    readonly Action changed;
    readonly Action<BrowserTile, bool> failed;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly RetryBudget retries = new();
    readonly CancellationTokenSource life = new();
    DateTime due,
        refreshDue;
    string? scheduledGet,
        requestedGet,
        knownGet;
    DateTime retryAfter;
    ulong currentNavigation;
    ulong? stoppedNavigation;
    public NetworkTrace? Trace { get; set; }
    bool dead;
    public bool Auth { get; private set; }
    public bool WebsiteFullscreen { get; private set; }
    public string? CurrentAddress { get; private set; }
    public string State { get; private set; } = "Initializing";
    public DateTime? LastSuccess { get; private set; }
    public CoreWebView2? Core => dead ? null : view.CoreWebView2;

    public BrowserTile(
        Panel model,
        BrowserSession session,
        Action changed,
        Action select,
        Action<BrowserTile, bool> failed
    )
    {
        Model = model;
        this.session = session;
        this.changed = changed;
        this.failed = failed;
        title.Click += (_, _) => select();
        chrome.Children.Add(title);
        void Control(string label, Action action)
        {
            var button = new Button { Content = label, Padding = new Thickness(4, 1, 4, 1) };
            button.Click += (_, _) =>
            {
                select();
                action();
            };
            chrome.Children.Add(button);
        }
        Control("Back", () =>
        {
            if (Core?.CanGoBack == true)
                Core.GoBack();
        });
        Control("Forward", () =>
        {
            if (Core?.CanGoForward == true)
                Core.GoForward();
        });
        Control("Reload", Reload);
        Control("Stop", Stop);
        view.GotKeyboardFocus += (_, _) => select();
        DockPanel.SetDock(chrome, Dock.Top);
        Surface.Children.Add(chrome);
        Surface.Children.Add(error);
        viewportHost.Children.Add(view);
        Surface.Children.Add(viewportHost);
        viewportHost.ScaleChanged += RefreshViewport;
        viewportHost.SizeChanged += (_, _) => RefreshViewport();

        Apply();
        timer.Tick += Tick;
    }

    public async Task Start()
    {
        var ct = life.Token;
        try
        {
            await session.Startup.WaitAsync(ct);
            try
            {
                var env = await session.Environment();
                ct.ThrowIfCancellationRequested();
                await view.EnsureCoreWebView2Async(env);
                ct.ThrowIfCancellationRequested();
                var core = view.CoreWebView2;
                session.Secure(core, true, () => Trace);
                core.SourceChanged += (_, _) =>
                {
                    CurrentAddress = core.Source;
                    changed();
                };
                core.ContainsFullScreenElementChanged += (_, _) =>
                {
                    WebsiteFullscreen = core.ContainsFullScreenElement;
                    Apply();
                    changed();
                };
                core.NavigationStarting += (_, e) =>
                {
                    Trace?.Add(
                        $"navigation {e.NavigationId} {(e.IsRedirected ? "redirect" : "start")} {Trace.Address(e.Uri)} canceled={e.Cancel}"
                    );
                    if (dead || e.Cancel || (e.IsRedirected && currentNavigation != e.NavigationId))
                        return;
                    if (!e.IsRedirected && currentNavigation != e.NavigationId)
                    {
                        if (State == "Loading" && currentNavigation != 0)
                            Trace?.Add(
                                $"navigation {currentNavigation} superseded by {e.NavigationId}"
                            );
                        stoppedNavigation = null;
                    }
                    currentNavigation = e.NavigationId;
                    retryAfter = DateTime.MinValue;
                    scheduledGet = null;
                    knownGet =
                        !e.IsRedirected
                        && Uri.TryCreate(requestedGet, UriKind.Absolute, out var u)
                        && u.AbsoluteUri == e.Uri
                            ? e.Uri
                            : null;
                    requestedGet = null;
                    Set("Loading");
                };
                core.WebResourceResponseReceived += (_, e) =>
                {
                    if (
                        dead
                        || knownGet != e.Request.Uri
                        || e.Request.Method != "GET"
                        || e.Response.StatusCode is not (429 or 503)
                        || !e.Response.Headers.Contains("Retry-After")
                    )
                        return;
                    string value = e.Response.Headers.GetHeader("Retry-After").Trim();
                    if (
                        uint.TryParse(
                            value,
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out uint seconds
                        )
                    )
                        retryAfter = DateTime.UtcNow.AddSeconds(seconds);
                    else if (
                        DateTimeOffset.TryParse(
                            value,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal,
                            out var date
                        )
                    )
                        retryAfter = date.UtcDateTime;
                    if (scheduledGet != null && retryAfter > due)
                        due = retryAfter;
                };
                core.NavigationCompleted += (_, e) =>
                {
                    Trace?.Add(
                        $"navigation {e.NavigationId} complete success={e.IsSuccess} HTTP={e.HttpStatusCode} webError={e.WebErrorStatus} stale={currentNavigation != e.NavigationId}"
                    );
                    if (dead || currentNavigation != e.NavigationId)
                        return;
                    if (
                        stoppedNavigation == e.NavigationId
                        && !e.IsSuccess
                        && e.WebErrorStatus
                            is CoreWebView2WebErrorStatus.OperationCanceled
                                or CoreWebView2WebErrorStatus.ConnectionAborted
                    )
                    {
                        Set("Stopped");
                        return;
                    }
                    Apply();
                    if (e.IsSuccess && e.HttpStatusCode < 400)
                    {
                        LastSuccess = DateTime.UtcNow;
                        retries.Reset();
                        Set("Loaded");
                        ScheduleRefresh();
                    }
                    else
                    {
                        Set(
                            "Navigation Failed",
                            e.HttpStatusCode >= 400
                                ? $"HTTP {e.HttpStatusCode}"
                                : e.WebErrorStatus.ToString()
                        );
                        if (
                            !Auth
                            && knownGet != null
                            && Urls.Startup(knownGet)
                            && (
                                e.HttpStatusCode is 408 or 429 or 502 or 503 or 504
                                || e.HttpStatusCode == 0
                                    && e.WebErrorStatus
                                        is CoreWebView2WebErrorStatus.Timeout
                                            or CoreWebView2WebErrorStatus.Disconnected
                                            or CoreWebView2WebErrorStatus.ConnectionReset
                                            or CoreWebView2WebErrorStatus.CannotConnect
                                            or CoreWebView2WebErrorStatus.HostNameNotResolved
                            )
                        )
                        {
                            var delay = retries.Next();
                            if (delay != null)
                            {
                                scheduledGet = knownGet;
                                due = DateTime.UtcNow + delay.Value;
                                if (retryAfter > due)
                                    due = retryAfter;
                                Diagnostics.Write("retry", $"{Model.Id} {retries.Attempts}");
                            }
                        }
                    }
                };
                core.ProcessFailed += (_, e) =>
                {
                    if (dead)
                        return;
                    Diagnostics.Write("process", $"{Model.Id} {e.ProcessFailedKind}");
                    if (
                        e.ProcessFailedKind
                        is CoreWebView2ProcessFailedKind.RenderProcessExited
                            or CoreWebView2ProcessFailedKind.BrowserProcessExited
                            or CoreWebView2ProcessFailedKind.FrameRenderProcessExited
                    )
                    {
                        Set("Crashed");
                        bool shared =
                            e.ProcessFailedKind
                            == CoreWebView2ProcessFailedKind.BrowserProcessExited;
                        Surface.Dispatcher.BeginInvoke(() =>
                        {
                            if (!dead)
                                failed(this, shared);
                        });
                    }
                };
                Apply();
                metricsReady = true;
                await UpdateViewport();
                ct.ThrowIfCancellationRequested();
                Go(Model.StartupUrl);
                timer.Start();
            }
            finally
            {
                session.Startup.Release();
            }
        }
        catch (OperationCanceledException) when (dead) { }
        catch (Exception ex)
        {
            if (!dead)
                Set("Navigation Failed", ex.GetType().Name);
        }
    }

    void ScheduleRefresh() =>
        refreshDue = DateTime.UtcNow.AddSeconds((double)Model.RefreshSeconds + Model.Home);

    void Tick(object? s, EventArgs e)
    {
        if (dead || Auth)
            return;
        if (scheduledGet != null && DateTime.UtcNow >= due)
        {
            var url = scheduledGet;
            Set("Recovering");
            Go(url);
        }
        else if (
            Model.RefreshSeconds >= 60
            && !view.IsKeyboardFocusWithin
            && State == "Loaded"
            && DateTime.UtcNow >= refreshDue
            && knownGet != null
            && Core?.Source == knownGet
        )
        {
            ScheduleRefresh();
            Go(knownGet);
        }
    }

    void Set(string state, string? reason = null)
    {
        State = state;
        error.Text = reason ?? state;
        bool show = state is "Crashed" or "Navigation Failed";
        view.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        error.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Diagnostics.Write("panel", $"{Model.Id} {state} {reason}");
        changed();
    }

    public void Apply()
    {
        title.Content = Model.Name;
        chrome.Visibility =
            Model.Clean || WebsiteFullscreen ? Visibility.Collapsed : Visibility.Visible;
        if (Core != null)
            view.ZoomFactor = Model.Zoom;
        RefreshViewport();
    }

    public void MarkAuth()
    {
        Auth = !Auth;
        scheduledGet = null;
        changed();
    }

    public void Go(string url)
    {
        if (Core == null || !Urls.Web(url))
            return;
        scheduledGet = null;
        requestedGet = url;
        Core.Navigate(url);
    }

    public void Reload()
    {
        retries.Reset();
        scheduledGet = null;
        if (State is "Navigation Failed" or "Crashed")
            Go(Model.StartupUrl);
        else
            Core?.Reload();
    }

    public void Stop()
    {
        scheduledGet = null;
        knownGet = null;
        if (State == "Loading")
        {
            stoppedNavigation = currentNavigation;
            Trace?.Add($"navigation {currentNavigation} operator requested Stop");
        }
        Core?.Stop();
    }

    public async Task ExitWebsite()
    {
        if (WebsiteFullscreen && Core != null)
            await Core.ExecuteScriptAsync(
                "document.fullscreenElement && document.exitFullscreen()"
            );
    }

    public void Dispose()
    {
        if (dead)
            return;
        Trace?.Add("panel disposed; capture ended");
        Trace?.Dispose();
        Trace = null;
        dead = true;
        timer.Stop();
        life.Cancel();
        view.Dispose();
        life.Dispose();
    }
}
