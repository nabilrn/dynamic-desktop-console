using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Ddc;

// Started in a separate process before the controller's single-instance gate. By default the
// only browser calls here are Environment.CreateAsync, EnsureCoreWebView2Async and Navigate.
internal sealed class ProbeWindow : Window
{
    internal WebView2 Browser { get; } = new();
    readonly TextBox address = new() { MinWidth = 260 };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    readonly bool shared;
    readonly string? folder;

    public ProbeWindow(bool shared, string? testFolder = null)
    {
        this.shared = shared;
        folder = testFolder;
        Title = "Standalone WebView2 comparison";
        Width = 900;
        Height = 650;
        var root = new DockPanel();
        var bar = new StackPanel { Margin = new Thickness(8) };
        bar.Children.Add(new Label { Content = "Trusted HTTP(S) address", Target = address });
        bar.Children.Add(address);
        var actions = new WrapPanel();
        var go = new Button { Content = "Navigate", IsEnabled = false };
        var inspect = new Button { Content = "Observe network", IsEnabled = false };
        actions.Children.Add(go);
        actions.Children.Add(inspect);
        bar.Children.Add(actions);
        bar.Children.Add(status);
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
                    $"Runtime {env.BrowserVersionString} · {(shared ? "shared DDC" : "separate comparison")} profile";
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
    };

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
        Height = 490;
        var root = new DockPanel { Margin = new Thickness(12) };
        var bar = new WrapPanel();
        void Button(string label, Action action)
        {
            var b = new Button
            {
                Content = label,
                Margin = new Thickness(2),
                Padding = new Thickness(6, 3, 6, 3),
            };
            b.Click += (_, _) => action();
            bar.Children.Add(b);
        }
        if (core != null)
            Button("Navigate once", () =>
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
            });
        if (tile != null || core == null)
        {
            Button("Baseline · separate profile", () => Launch(false));
            Button("Baseline · shared DDC profile", () => Launch(true));
        }
        Button("Copy redacted trace", () =>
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
        root.Children.Add(bar);
        root.Children.Add(output);
        Content = root;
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
