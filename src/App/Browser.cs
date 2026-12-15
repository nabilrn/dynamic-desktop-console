using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Ddc;

internal readonly record struct BrowserTelemetry(int Renderers, int Processes, long MemoryMb);

internal sealed class BrowserSession(Window owner, string? dataDirectory = null)
{
    Task<CoreWebView2Environment>? environment;
    readonly HashSet<Window> dialogs = [];
    int generation;
    public readonly SemaphoreSlim Startup = new(2);

    public Task<CoreWebView2Environment> Environment()
    {
        if (environment is null || environment.IsFaulted)
        {
            var options = new CoreWebView2EnvironmentOptions(
                additionalBrowserArguments:
                    "--disable-features=ProcessPerSiteUpToMainFrameThreshold " +
                    "--enable-gpu-rasterization " +
                    "--enable-zero-copy " +
                    "--disable-smooth-scrolling " +
                    "--num-raster-threads=1 " +
                    "--js-flags=--max-old-space-size=384"
            );
            environment = CoreWebView2Environment.CreateAsync(
                null,
                dataDirectory ?? Path.Combine(ConsoleApp.Root, "webview2"),
                options
            );
        }
        return environment;
    }

    public Task<CoreWebView2Environment> FallbackToDefaultEnvironment()
    {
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

    public Task<BrowserTelemetry?> SampleTelemetryAsync(bool belowNormalRenderers = false)
    {
        if (environment is not { IsCompletedSuccessfully: true } envTask)
            return Task.FromResult<BrowserTelemetry?>(null);
        IReadOnlyList<CoreWebView2ProcessInfo> infos;
        try
        {
            infos = envTask.Result.GetProcessInfos();
        }
        catch
        {
            return Task.FromResult<BrowserTelemetry?>(null);
        }
        var snapshot = infos.Select(i => (i.ProcessId, i.Kind)).ToArray();
        var targetPriority = belowNormalRenderers
            ? ProcessPriorityClass.BelowNormal
            : ProcessPriorityClass.Normal;
        return Task.Run<BrowserTelemetry?>(() =>
        {
            int renderers = 0, total = 0;
            long bytes = 0;
            foreach (var (pid, kind) in snapshot)
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    bytes += proc.WorkingSet64;
                    total++;
                    if (kind == CoreWebView2ProcessKind.Renderer)
                    {
                        renderers++;
                        if (proc.PriorityClass != targetPriority)
                            proc.PriorityClass = targetPriority;
                    }
                }
                catch { }
            }
            return new BrowserTelemetry(renderers, total, bytes / (1024 * 1024));
        });
    }

    // Only an explicitly navigated RFC1918 HTTPS host with a name mismatch is eligible.
    // WebView2 caches approvals by host + certificate, not by port, for the browser session.
    internal static bool CanOfferCertificateException(string? target, string request, CoreWebView2WebErrorStatus error)
    {
        if (error != CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect
            || !Uri.TryCreate(target, UriKind.Absolute, out var t)
            || !Uri.TryCreate(request, UriKind.Absolute, out var r)
            || t.Scheme != "https" || r.Scheme != "https"
            || t.UserInfo.Length != 0 || r.UserInfo.Length != 0
            || t.Host != r.Host || t.Port != r.Port
            || !IPAddress.TryParse(t.Host, out var ip))
            return false;
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168));
    }

    public void Secure(CoreWebView2 core, bool allowPopup, Func<NetworkTrace?>? capture = null,
        Func<string?>? explicitTarget = null, Action? certificateApproved = null)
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
        s.IsStatusBarEnabled = false;
        s.IsSwipeNavigationEnabled = false;
        s.IsPinchZoomEnabled = false;
        core.IsMuted = true;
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
            e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            var target = explicitTarget?.Invoke();
            if (!owner.IsVisible || !CanOfferCertificateException(target, e.RequestUri, e.ErrorStatus))
            {
                capture?.Invoke()?.Add($"certificate failure={e.ErrorStatus} decision=cancel");
                return;
            }
            string request = e.RequestUri;
            string authority = new Uri(request).GetLeftPart(UriPartial.Authority);
            string fingerprint;
            try
            {
                using var cert = X509Certificate2.CreateFromPem(e.ServerCertificate.ToPemEncoding());
                if (DateTime.Now < cert.NotBefore || DateTime.Now > cert.NotAfter)
                    return;
                fingerprint = cert.GetCertHashString(HashAlgorithmName.SHA256);
            }
            catch (Exception ex)
            {
                capture?.Invoke()?.Add("certificate inspection failed: " + ex.GetType().Name);
                return;
            }
            var deferral = e.GetDeferral();
            int requestGeneration = generation;
            owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (requestGeneration != generation || !owner.IsVisible || explicitTarget?.Invoke() != target)
                        return;
                    bool approved = StudioDialog.Confirm(
                        owner,
                        "Certificate name mismatch",
                        $"The TLS certificate does not match {authority}.\n\nSHA-256 fingerprint:\n{fingerprint}\n\nOnly continue if your administrator has independently verified this exact fingerprint and permits access. A wrong certificate can expose credentials. Approval applies to this host and certificate for the browser session (including other ports and shared panels).",
                        confirmLabel: "Trust for session",
                        cancelLabel: "Cancel",
                        destructive: true,
                        icon: MahApps.Metro.IconPacks.PackIconLucideKind.ShieldAlert
                    );
                    if (approved && requestGeneration == generation
                        && owner.IsVisible && explicitTarget?.Invoke() == target)
                    {
                        e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
                        certificateApproved?.Invoke();
                    }
                }
                catch (Exception ex)
                {
                    capture?.Invoke()?.Add("certificate decision failed: " + ex.GetType().Name);
                }
                finally
                {
                    capture?.Invoke()?.Add($"certificate failure={e.ErrorStatus} decision={e.Action}");
                    deferral.Complete();
                }
            }));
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
                        Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x14)),
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Content = view,
                    };
                    DarkWindowChrome.Apply(popup);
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
    bool? appliedReducedMotion;
    bool occluded;
    bool responseHooked;
    bool capturingThumbnail;
    int suspendGeneration;
    public System.Windows.Media.Imaging.BitmapImage? Thumbnail { get; private set; }
    public byte[]? LastThumbnailBytes { get; private set; }
    readonly Func<bool> performanceMode;
    readonly Func<int> recycleHours;
    readonly Func<int> renderScalePercent;
    int configuredRecycleHours;
    DateTime recycleDue = DateTime.MaxValue;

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
            bool perf = performanceMode();
            int scalePct = Math.Clamp(renderScalePercent(), 50, 100);
            var dpi = VisualTreeHelper.GetDpi(viewportHost);
            double physW = viewportHost.ActualWidth * dpi.DpiScaleX;
            double physH = viewportHost.ActualHeight * dpi.DpiScaleY;
            bool desktop = spec.Mode == ViewportMode.VirtualDesktop;
            bool scaledNative = !desktop && scalePct < 100 && physW > 1280 && physH > 720;
            int effW, effH;
            double factor;
            if (desktop)
            {
                (effW, effH) = spec.EffectiveSize(physW, physH, perf, scalePct);
                factor = spec.ScaleFor(physW, physH, effW, effH);
            }
            else if (scaledNative)
            {
                double s = scalePct / 100.0;
                effW = Math.Max(1280, (int)Math.Round(physW * s));
                effH = Math.Max(720, (int)Math.Round(physH * s));
                factor = Math.Min(physW / effW, physH / effH);
            }
            else
            {
                effW = spec.Width;
                effH = spec.Height;
                factor = 1;
            }
            // Chromium accepts compositor magnification up to 10; keep margins and input in sync.
            factor = Math.Min(factor, 10 * dpi.DpiScaleX);
            view.Width = desktop ? effW * factor / dpi.DpiScaleX : viewportHost.ActualWidth;
            view.Height = desktop
                ? effH * factor / dpi.DpiScaleY
                : viewportHost.ActualHeight;
            Canvas.SetLeft(view, (viewportHost.ActualWidth - view.Width) / 2);
            Canvas.SetTop(view, (viewportHost.ActualHeight - view.Height) / 2);
            if (!metricsReady || Core is not { } core)
                continue;
            if (appliedReducedMotion != perf)
            {
                await core.CallDevToolsProtocolMethodAsync(
                    "Emulation.setEmulatedMedia",
                    perf
                        ? "{\"features\":[{\"name\":\"prefers-reduced-motion\",\"value\":\"reduce\"}]}"
                        : "{\"features\":[]}"
                );
                core.MemoryUsageTargetLevel = perf || occluded
                    ? CoreWebView2MemoryUsageTargetLevel.Low
                    : CoreWebView2MemoryUsageTargetLevel.Normal;
                appliedReducedMotion = perf;
            }
            string? metrics = desktop || scaledNative
                ? JsonSerializer.Serialize(
                    new
                    {
                        width = effW,
                        height = effH,
                        screenWidth = effW,
                        screenHeight = effH,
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

    public void SetOccluded(bool hidden)
    {
        if (dead || occluded == hidden)
            return;
        occluded = hidden;
        int gen = ++suspendGeneration;
        if (Core is not { } core)
            return;
        if (!hidden)
        {
            try
            {
                core.Resume();
                core.MemoryUsageTargetLevel = performanceMode()
                    ? CoreWebView2MemoryUsageTargetLevel.Low
                    : CoreWebView2MemoryUsageTargetLevel.Normal;
            }
            catch { }
        }
        else
        {
            _ = SuspendIfStillOccludedAsync(core, gen);
        }
    }

    async Task SuspendIfStillOccludedAsync(CoreWebView2 core, int gen)
    {
        try
        {
            await Task.Delay(250, life.Token);
            if (dead || !occluded || gen != suspendGeneration || Core != core)
                return;
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await core.TrySuspendAsync();
        }
        catch { }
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
        Foreground = new SolidColorBrush(Color.FromRgb(0x98, 0x98, 0xA3)),
        FontSize = 14,
        TextAlignment = TextAlignment.Center,
    };
    readonly TextBlock errorTitle = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF5)),
        FontSize = 18,
        FontWeight = FontWeights.Medium,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(0, 0, 0, 6),
    };
    readonly TextBlock errorHost = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x7A)),
        FontSize = 12,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(0, 0, 0, 10),
    };
    readonly Grid errorOverlay = new()
    {
        Background = new SolidColorBrush(Color.FromRgb(0x07, 0x07, 0x08)),
        Visibility = Visibility.Collapsed,
    };
    readonly BrowserSession session;
    readonly Action changed;
    readonly Action<BrowserTile, bool> failed;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly RetryBudget retries = new();
    readonly CancellationTokenSource life = new();
    readonly HttpClient probeClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };
    CancellationTokenSource? probeCancellation;
    string probeUrl = "";
    int probeInterval = 30;
    int probeGeneration;
    bool probeRunning;
    DateTime probeDue = DateTime.MaxValue;
    DateTime due,
        refreshDue;
    string? scheduledGet,
        requestedGet,
        knownGet;
    string? explicitCertificateTarget;
    DateTime retryAfter;
    ulong currentNavigation;
    ulong? stoppedNavigation;
    public NetworkTrace? Trace { get; set; }
    bool dead;
    bool hideUntilLoaded;
    bool retryNavigation;
    public bool Auth { get; private set; }
    public bool WebsiteFullscreen { get; private set; }
    public string? CurrentAddress { get; private set; }
    public string State { get; private set; } = "Initializing";
    public DateTime? LastSuccess { get; private set; }
    public int? LastHttpStatus { get; private set; }
    public string ProbeHealth { get; private set; } = "Disabled";
    public DateTime? LastProbe { get; private set; }
    public int? LastProbeHttpStatus { get; private set; }
    public long? LastProbeLatencyMs { get; private set; }
    public string? LastProbeError { get; private set; }
    public bool RetryPending => scheduledGet != null || retryNavigation;
    public string Health => Auth ? "Auth Required" : RetryPending ? "Retrying" : State switch
    {
        "Loaded" => "Healthy",
        "Initializing" or "Loading" or "Recovering" => "Loading",
        "Navigation Failed" or "Crashed" => "Failed",
        "Stopped" => "Stopped",
        _ => State,
    };
    public CoreWebView2? Core => dead ? null : view.CoreWebView2;

    public BrowserTile(
        Panel model,
        BrowserSession session,
        Action changed,
        Action select,
        Action<BrowserTile, bool> failed,
        Func<bool>? performanceMode = null,
        Func<int>? recycleHours = null,
        Func<int>? renderScalePercent = null
    )
    {
        Model = model;
        this.session = session;
        this.changed = changed;
        this.failed = failed;
        this.performanceMode = performanceMode ?? (() => false);
        this.recycleHours = recycleHours ?? (() => 0);
        this.renderScalePercent = renderScalePercent ?? (() => 100);
        NetworkChange.NetworkAvailabilityChanged += NetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += NetworkAddressChanged;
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
        var errorCard = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 440,
            Margin = new Thickness(24),
            Padding = new Thickness(24, 18, 24, 18),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x16)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x25)),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Children = { errorTitle, errorHost, error },
            },
        };
        errorOverlay.Children.Add(errorCard);

        DockPanel.SetDock(chrome, Dock.Top);
        Surface.Children.Add(chrome);
        Surface.Children.Add(errorOverlay);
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
                try
                {
                    await view.EnsureCoreWebView2Async(env);
                }
                catch (System.Runtime.InteropServices.COMException) when (!dead && !ct.IsCancellationRequested)
                {
                    // Another WebView2 process (e.g. stock ProbeWindow) may still be exiting or holding
                    // the shared user data folder with default options; retry briefly, then attach cleanly.
                    await Task.Delay(500, ct);
                    try
                    {
                        await view.EnsureCoreWebView2Async(env);
                    }
                    catch (System.Runtime.InteropServices.COMException) when (!dead && !ct.IsCancellationRequested)
                    {
                        env = await session.FallbackToDefaultEnvironment();
                        ct.ThrowIfCancellationRequested();
                        await view.EnsureCoreWebView2Async(env);
                    }
                }
                ct.ThrowIfCancellationRequested();
                var core = view.CoreWebView2;
                session.Secure(core, true, () => Trace,
                    () => dead ? null : explicitCertificateTarget,
                    () =>
                    {
                        if (!dead && !hideUntilLoaded)
                        {
                            view.Visibility = Visibility.Visible;
                            errorOverlay.Visibility = Visibility.Collapsed;
                        }
                    });
                core.SourceChanged += (_, _) =>
                {
                    if (dead)
                        return;
                    CurrentAddress = core.Source;
                    changed();
                };
                core.ContainsFullScreenElementChanged += (_, _) =>
                {
                    if (dead)
                        return;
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
                        explicitCertificateTarget = requestedGet != null
                            && Uri.TryCreate(requestedGet, UriKind.Absolute, out var requested)
                            && requested.AbsoluteUri == e.Uri ? e.Uri : null;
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
                    SetResponseHook(core, knownGet != null);
                    Set(retryNavigation ? "Retrying" : "Loading");
                };
                core.NavigationCompleted += (_, e) =>
                {
                    Trace?.Add(
                        $"navigation {e.NavigationId} complete success={e.IsSuccess} HTTP={e.HttpStatusCode} webError={e.WebErrorStatus} stale={currentNavigation != e.NavigationId}"
                    );
                    if (dead || currentNavigation != e.NavigationId)
                        return;
                    if (e.HttpStatusCode is not (429 or 503))
                        SetResponseHook(core, false);
                    LastHttpStatus = e.HttpStatusCode > 0 ? e.HttpStatusCode : null;
                    retryNavigation = false;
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
                        explicitCertificateTarget = null;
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
                                changed();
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
                if (performanceMode() && Model.Home > 0)
                    await Task.Delay(Model.Home * 120, ct);
                Go(Model.StartupUrl);
                if (occluded)
                    _ = SuspendIfStillOccludedAsync(core, ++suspendGeneration);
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

    void SetResponseHook(CoreWebView2 core, bool attach)
    {
        if (attach == responseHooked)
            return;
        if (attach)
            core.WebResourceResponseReceived += OnResponseReceived;
        else
            core.WebResourceResponseReceived -= OnResponseReceived;
        responseHooked = attach;
    }

    void OnResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        if (
            dead
            || knownGet == null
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
        if (scheduledGet != null && sender is CoreWebView2 core)
            SetResponseHook(core, false);
    }

    void NetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
            QueueNetworkRecovery("availability restored");
    }

    void NetworkAddressChanged(object? sender, EventArgs e) =>
        QueueNetworkRecovery("network address changed");

    void QueueNetworkRecovery(string reason)
    {
        if (dead || Surface.Dispatcher.HasShutdownStarted || Surface.Dispatcher.HasShutdownFinished)
            return;
        Surface.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (dead || scheduledGet == null || Auth || State != "Navigation Failed")
                return;
            // A network event may accelerate a transient retry, but never override
            // an origin server's explicit Retry-After instruction.
            DateTime now = DateTime.UtcNow;
            due = retryAfter > now ? retryAfter : now;
            Diagnostics.Write("network-recovery", $"{Model.Id} {reason} attempt={retries.Attempts}");
            changed();
        }));
    }

    internal void NotifyNetworkRestored() => QueueNetworkRecovery("network restored");
    void ScheduleRefresh() =>
        refreshDue = DateTime.UtcNow.AddSeconds((double)Model.RefreshSeconds + Model.Home);

    void ConfigureRecycle()
    {
        int next = Math.Clamp(recycleHours(), 0, 168);
        if (next == configuredRecycleHours)
            return;
        configuredRecycleHours = next;
        recycleDue = next > 0
            ? DateTime.UtcNow.AddHours(next).AddSeconds(Model.Home * 90)
            : DateTime.MaxValue;
    }

    void Tick(object? s, EventArgs e)
    {
        if (dead)
            return;
        if (probeUrl.Length > 0 && !probeRunning && DateTime.UtcNow >= probeDue)
            _ = ProbeNowAsync();
        if (Auth)
            return;
        if (scheduledGet != null && DateTime.UtcNow >= due)
        {
            var url = scheduledGet;
            Set("Retrying");
            Go(url, retry: true);
        }
        else if (
            configuredRecycleHours > 0
            && !view.IsKeyboardFocusWithin
            && State == "Loaded"
            && DateTime.UtcNow >= recycleDue
        )
        {
            recycleDue = DateTime.UtcNow.AddHours(configuredRecycleHours).AddSeconds(Model.Home * 90);
            Diagnostics.Write("recycle", $"{Model.Id} {configuredRecycleHours}h");
            if (knownGet != null && Core?.Source == knownGet)
                Go(knownGet);
            else
                Core?.Reload();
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

    void ConfigureProbe()
    {
        string nextUrl = Model.HealthProbeUrl?.Trim() ?? "";
        int nextInterval = Model.HealthProbeIntervalSeconds;
        if (probeUrl == nextUrl && probeInterval == nextInterval)
            return;
        probeGeneration++;
        probeCancellation?.Cancel();
        probeCancellation = null;
        probeRunning = false;
        probeUrl = nextUrl;
        probeInterval = nextInterval;
        LastProbe = null;
        LastProbeHttpStatus = null;
        LastProbeLatencyMs = null;
        LastProbeError = null;
        ProbeHealth = probeUrl.Length == 0 ? "Disabled" : "Waiting";
        probeDue = probeUrl.Length == 0 ? DateTime.MaxValue : DateTime.UtcNow;
        changed();
    }

    internal async Task ProbeNowAsync()
    {
        if (dead || probeUrl.Length == 0 || probeRunning)
            return;
        int generation = probeGeneration;
        string url = probeUrl;
        probeRunning = true;
        ProbeHealth = "Checking";
        changed();
        var watch = Stopwatch.StartNew();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        probeCancellation = cancellation;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await probeClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellation.Token
            );
            if (dead || generation != probeGeneration)
                return;
            LastProbeHttpStatus = (int)response.StatusCode;
            LastProbe = DateTime.UtcNow;
            LastProbeLatencyMs = watch.ElapsedMilliseconds;
            LastProbeError = null;
            ProbeHealth = response.IsSuccessStatusCode ? "Healthy" : "Failed";
        }
        catch (OperationCanceledException)
        {
            if (!dead && generation == probeGeneration)
            {
                LastProbe = DateTime.UtcNow;
                LastProbeLatencyMs = watch.ElapsedMilliseconds;
                LastProbeHttpStatus = null;
                LastProbeError = "Timeout";
                ProbeHealth = "Timeout";
            }
        }
        catch (Exception ex)
        {
            if (!dead && generation == probeGeneration)
            {
                LastProbe = DateTime.UtcNow;
                LastProbeLatencyMs = watch.ElapsedMilliseconds;
                LastProbeHttpStatus = null;
                LastProbeError = ex.GetType().Name;
                ProbeHealth = "Unavailable";
            }
        }
        finally
        {
            if (generation == probeGeneration)
            {
                probeRunning = false;
                probeDue = DateTime.UtcNow.AddSeconds(probeInterval);
                if (ReferenceEquals(probeCancellation, cancellation))
                    probeCancellation = null;
                if (!dead)
                    changed();
            }
            cancellation.Dispose();
        }
    }

    void Set(string state, string? reason = null)
    {
        if (dead)
            return;
        if (state == "Crashed")
        {
            retryNavigation = false;
            scheduledGet = null;
        }
        State = state;
        if (state is "Crashed" or "Navigation Failed")
            hideUntilLoaded = true;
        else if (state == "Loaded")
            hideUntilLoaded = false;
        // Never flash the previous document during retries after a failed navigation.
        errorTitle.Text = Model.Name;
        errorHost.Text = Uri.TryCreate(Model.StartupUrl, UriKind.Absolute, out var eu) ? eu.Authority : Model.StartupUrl;
        error.Text = reason ?? state;
        bool show = hideUntilLoaded;
        view.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        errorOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Diagnostics.Write("panel", $"{Model.Id} {state} {reason}");
        changed();
    }

    public void Apply()
    {
        if (dead)
            return;
        ConfigureProbe();
        ConfigureRecycle();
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

    public void Go(string url, bool retry = false)
    {
        if (Core == null || !Urls.Web(url))
            return;
        retryNavigation = retry;
        scheduledGet = null;
        requestedGet = url;
        SetResponseHook(Core, true);
        Core.Navigate(url);
    }

    public void Reload()
    {
        retryNavigation = false;
        retries.Reset();
        scheduledGet = null;
        if (State is "Navigation Failed" or "Crashed")
            Go(Model.StartupUrl);
        else
            Core?.Reload();
    }

    public void Stop()
    {
        retryNavigation = false;
        scheduledGet = null;
        knownGet = null;
        explicitCertificateTarget = null;
        if (Core != null)
            SetResponseHook(Core, false);
        if (State == "Loading")
        {
            stoppedNavigation = currentNavigation;
            Trace?.Add($"navigation {currentNavigation} operator requested Stop");
        }
        Core?.Stop();
    }

    public async Task<bool> CaptureThumbnailAsync(int decodeWidth = 480)
    {
        if (
            dead
            || occluded
            || capturingThumbnail
            || Core is not { } core
            || State is not ("Loaded" or "Loading")
        )
            return false;
        capturingThumbnail = true;
        try
        {
            byte[]? bytes = null;
            try
            {
                using var ms = new MemoryStream();
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
                if (!dead && ms.Length > 0)
                    bytes = ms.ToArray();
            }
            catch { }

            if (!dead && (bytes == null || bytes.Length == 0))
            {
                // Fallback for VirtualDesktop / high-DPI displays where CapturePreviewAsync skips
                string raw = await core.CallDevToolsProtocolMethodAsync(
                    "Page.captureScreenshot",
                    "{\"format\":\"jpeg\",\"quality\":72,\"fromSurface\":true}"
                );
                if (!dead && !string.IsNullOrEmpty(raw))
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.GetString() is { Length: > 0 } b64)
                        bytes = Convert.FromBase64String(b64);
                }
            }

            if (dead || bytes == null || bytes.Length == 0)
                return false;
            byte[] captured = bytes;
            var bmp = await Task.Run(() =>
            {
                using var src = new MemoryStream(captured);
                var img = new System.Windows.Media.Imaging.BitmapImage();
                img.BeginInit();
                img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                img.DecodePixelWidth = decodeWidth;
                img.StreamSource = src;
                img.EndInit();
                img.Freeze();
                return img;
            });
            if (dead)
                return false;
            Thumbnail = bmp;
            LastThumbnailBytes = captured;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            capturingThumbnail = false;
        }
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
        dead = true;
        timer.Stop();
        NetworkChange.NetworkAvailabilityChanged -= NetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= NetworkAddressChanged;
        scheduledGet = null;
        knownGet = null;
        requestedGet = null;
        explicitCertificateTarget = null;
        life.Cancel();
        probeGeneration++;
        probeCancellation?.Cancel();
        probeCancellation = null;
        probeClient.Dispose();
        try
        {
            Trace?.Add("panel disposed; capture ended");
            Trace?.Dispose();
        }
        finally
        {
            Trace = null;
            try { view.Dispose(); }
            finally { life.Dispose(); }
        }
    }
}
