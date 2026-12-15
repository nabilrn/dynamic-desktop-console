using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using MahApps.Metro.IconPacks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Ddc;

// Started in a separate process before the controller's single-instance gate. By default the
// only browser calls here are Environment.CreateAsync, EnsureCoreWebView2Async and Navigate.
internal sealed class ProbeWindow : Window
{
    internal WebView2 Browser { get; } = new();
    readonly TextBox address = new() { MinWidth = 280 };
    readonly TextBlock status = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 11.5,
        Margin = new Thickness(0, 6, 0, 0),
    };
    readonly bool shared;
    readonly string? folder;

    static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    static Style? StyleRes(string key) =>
        Application.Current?.TryFindResource(key) as Style;

    static FontFamily FontUI =>
        Application.Current?.TryFindResource("FontUI") as FontFamily ?? new FontFamily("Segoe UI");

    public ProbeWindow(bool shared, string? testFolder = null)
    {
        this.shared = shared;
        folder = testFolder;
        Title = "Standalone WebView2 comparison";
        Width = 920;
        Height = 660;
        Background = Res("ShellBg", Color.FromRgb(0x11, 0x11, 0x14));
        Foreground = Res("TextPrimary", Color.FromRgb(0xF4, 0xF4, 0xF5));
        FontFamily = FontUI;
        DarkWindowChrome.Apply(this);

        status.Foreground = Res("TextMuted", Color.FromRgb(0x6E, 0x6E, 0x7A));

        var root = new DockPanel();
        var bar = new Border
        {
            Background = Res("ShellBg", Color.FromRgb(0x11, 0x11, 0x14)),
            BorderBrush = Res("BorderHairline", Color.FromRgb(0x16, 0x16, 0x1B)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10, 14, 10),
        };
        var barStack = new StackPanel();
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(address, 0);
        row.Children.Add(address);

        var go = new Button
        {
            Content = "Navigate",
            IsEnabled = false,
            Margin = new Thickness(8, 0, 0, 0),
            Style = StyleRes("PrimaryPill"),
        };
        Grid.SetColumn(go, 1);
        row.Children.Add(go);

        var inspect = new Button
        {
            Content = "Observe network",
            IsEnabled = false,
            Margin = new Thickness(6, 0, 0, 0),
        };
        Grid.SetColumn(inspect, 2);
        row.Children.Add(inspect);

        barStack.Children.Add(row);
        barStack.Children.Add(status);
        bar.Child = barStack;

        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(Browser);
        Content = root;

        Loaded += async (_, _) =>
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(
                    null,
                    folder
                        ?? Path.Combine(
                            ConsoleApp.Root,
                            shared ? "webview2" : "webview2-comparison"
                        )
                );
                await Browser.EnsureCoreWebView2Async(env);
                status.Text =
                    $"Runtime {env.BrowserVersionString}  —  {(shared ? "shared DDC" : "separate comparison")} profile";
                go.IsEnabled = inspect.IsEnabled = true;
            }
            catch (Exception ex)
            {
                status.Text = "WebView2 initialization failed: " + ex.GetType().Name;
            }
        };
        go.Click += (_, _) =>
        {
            if (Urls.Web(address.Text))
                Browser.CoreWebView2.Navigate(address.Text);
            else
                status.Text = "Enter an absolute HTTP(S) address without user information.";
        };
        inspect.Click += (_, _) =>
            new TraceWindow(
                this,
                null,
                Browser.CoreWebView2,
                shared ? "shared DDC baseline" : "separate baseline",
                () => address.Text
            ).ShowDialog();
        Closed += (_, _) => Browser.Dispose();
    }
}

internal sealed class TraceWindow : Window
{
    readonly NetworkTrace trace = new();
    readonly TextBox output = new()
    {
        IsReadOnly = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        AcceptsReturn = true,
        FontSize = 12,
        Padding = new Thickness(12, 10, 12, 10),
        BorderThickness = new Thickness(1),
    };

    static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    static Style? StyleRes(string key) =>
        Application.Current?.TryFindResource(key) as Style;

    static FontFamily FontUI =>
        Application.Current?.TryFindResource("FontUI") as FontFamily ?? new FontFamily("Segoe UI");

    public TraceWindow(
        Window owner,
        BrowserTile? tile,
        CoreWebView2? core,
        string profile,
        Func<string?> url
    )
    {
        Owner = owner;
        Title = "Connection diagnostics";
        Width = 780;
        Height = 500;
        MinWidth = 560;
        MinHeight = 360;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("ShellBg", Color.FromRgb(0x11, 0x11, 0x14));
        Foreground = Res("TextPrimary", Color.FromRgb(0xF4, 0xF4, 0xF5));
        FontFamily = FontUI;
        WindowChrome.SetWindowChrome(
            this,
            new WindowChrome
            {
                CaptionHeight = 42,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12),
            }
        );
        DarkWindowChrome.Apply(this);

        output.Background = Res("StageBg", Color.FromRgb(0x07, 0x07, 0x08));
        output.Foreground = Res("TextSecondary", Color.FromRgb(0x98, 0x98, 0xA3));
        output.BorderBrush = Res("BorderHairline", Color.FromRgb(0x16, 0x16, 0x1B));

        var outer = new Border
        {
            Background = Res("ShellBg", Color.FromRgb(0x11, 0x11, 0x14)),
            BorderBrush = Res("BorderSubtle", Color.FromRgb(0x1E, 0x1E, 0x25)),
            BorderThickness = new Thickness(1),
        };

        var root = new DockPanel();

        // Top custom titlebar
        var titleBar = new DockPanel
        {
            Height = 42,
            Margin = new Thickness(16, 0, 8, 0),
            LastChildFill = true,
        };
        var closeBtn = new Button
        {
            Style = StyleRes("IconButton"),
            Width = 28,
            Height = 28,
            MinHeight = 28,
            ToolTip = "Close",
            Content = new PackIconLucide { Kind = PackIconLucideKind.X, Width = 13, Height = 13 },
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        titleBar.Children.Add(closeBtn);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new PackIconLucide
        {
            Kind = PackIconLucideKind.Activity,
            Width = 14,
            Height = 14,
            Foreground = Res("TextMuted", Color.FromRgb(0x6E, 0x6E, 0x7A)),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "Connection diagnostics",
            FontSize = 13,
            FontWeight = FontWeights.Normal,
            Foreground = Res("TextPrimary", Color.FromRgb(0xF4, 0xF4, 0xF5)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleBar.Children.Add(titleStack);
        DockPanel.SetDock(titleBar, Dock.Top);
        root.Children.Add(titleBar);

        var body = new DockPanel { Margin = new Thickness(16, 4, 16, 16) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        void AddButton(string label, Action action, bool primary = false)
        {
            var b = new Button
            {
                Content = label,
                Margin = new Thickness(0, 0, 6, 4),
                Padding = new Thickness(12, 5, 12, 5),
                MinHeight = 30,
                Style = primary ? StyleRes("PrimaryPill") : null,
            };
            b.Click += (_, _) => action();
            bar.Children.Add(b);
        }
        if (core != null)
            AddButton("Navigate once", () =>
            {
                var target = url();
                if (!Urls.Web(target))
                {
                    trace.Add("Enter a valid HTTP(S) address first.");
                    return;
                }
                trace.Add("operator navigated to " + trace.Address(target));
                _ = trace.ProxyHint(target!);
                if (tile != null)
                    tile.Go(target!);
                else
                    core.Navigate(target!);
            }, primary: true);
        if (tile != null || core == null)
        {
            AddButton("Baseline (separate profile)", () => Launch(false));
            AddButton("Baseline (shared profile)", () => Launch(true));
        }
        AddButton("Copy redacted trace", () =>
        {
            try
            {
                Clipboard.SetText(trace.Text);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                trace.Add("Clipboard busy");
            }
        });
        DockPanel.SetDock(bar, Dock.Top);
        body.Children.Add(bar);
        body.Children.Add(output);
        root.Children.Add(body);
        outer.Child = root;
        Content = outer;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        int revision = -1;
        timer.Tick += (_, _) =>
        {
            if (revision == trace.Revision)
                return;
            revision = trace.Revision;
            output.Text = trace.Text;
            output.ScrollToEnd();
        };
        Loaded += async (_, _) =>
        {
            timer.Start();
            if (core == null)
            {
                trace.Add(
                    "Start the wall and select an initialized panel to capture DDC, or open a standalone baseline."
                );
                return;
            }
            if (tile != null)
                tile.Trace = trace;
            await trace.Attach(core, profile);
            trace.Add(
                "Choose Navigate once to capture the request. Closing this window stops observation."
            );
        };
        Closed += (_, _) =>
        {
            timer.Stop();
            if (tile?.Trace == trace)
                tile.Trace = null;
            trace.Dispose();
        };
        void Launch(bool shared)
        {
            try
            {
                Process.Start(
                    new ProcessStartInfo(
                        Environment.ProcessPath!,
                        shared ? "--webview-probe --shared-profile" : "--webview-probe"
                    )
                    {
                        UseShellExecute = false,
                    }
                );
            }
            catch (Exception ex)
            {
                trace.Add("Baseline launch failed: " + ex.GetType().Name);
            }
        }
    }
}
