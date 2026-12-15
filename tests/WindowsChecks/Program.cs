using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Ddc;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace WindowsChecks;

static class Program
{
    [System.Runtime.InteropServices.DllImport("user32")]
    static extern bool IsWindowVisible(nint h);

    static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    [STAThread]
    static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int result = 1;
        app.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                var fixedNow = new DateTime(2026, 12, 14, 7, 0, 0, DateTimeKind.Utc);
                Check(Controller.SuccessAge(null, fixedNow) == "—", "missing navigation success has no age");
                Check(Controller.SuccessAge(fixedNow.AddSeconds(-125), fixedNow) == "2m ago", "navigation success age uses elapsed minutes");
                Check(Controller.SuccessAge(fixedNow.AddHours(-26), fixedNow) == "1d ago", "navigation success age scales to days");
                Check(Controller.SuccessAge(fixedNow.AddSeconds(10), fixedNow) == "0s ago", "future clock skew is clamped");

                if (args.Contains("--connectivity"))
                    await ConnectivityCheck.Run();
                else if (args.Contains("--dpi-matrix"))
                    await DpiMatrix.Run(CheckDesktop);
                else
                    await Exercise();
                result = 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
            }
            finally
            {
                app.Shutdown();
            }
        });
        app.Run();
        return result;
    }

    static async Task Until(Func<bool> test)
    {
        var sw = Stopwatch.StartNew();
        while (!test())
        {
            if (sw.Elapsed > TotalTimeout)
                throw new TimeoutException("Expected browser state did not arrive.");
            await Task.Delay(100);
        }
    }

    sealed class ScratchProfile : IDisposable
    {
        public string Path { get; } =
            System.IO.Directory.CreateTempSubdirectory("ddc-smoke-").FullName;

        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(Path, true);
            }
            catch (System.IO.IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(90);

    static async Task ClickFixture(CoreWebView2 core, string id)
    {
        // Dispatch a trusted pointer gesture to the actual fixture button after focusing its view.
        using var point = JsonDocument.Parse(
            await core.ExecuteScriptAsync(
                "(()=>{const b=document.getElementById('"
                    + id
                    + "');b.scrollIntoView();const r=b.getBoundingClientRect();return [r.x+r.width/2,r.y+r.height/2]})()"
            )
        );
        var x = point.RootElement[0].GetDouble();
        var y = point.RootElement[1].GetDouble();
        foreach (var type in new[] { "mousePressed", "mouseReleased" })
            await core.CallDevToolsProtocolMethodAsync(
                "Input.dispatchMouseEvent",
                JsonSerializer.Serialize(
                    new
                    {
                        type,
                        x,
                        y,
                        button = "left",
                        clickCount = 1,
                    }
                )
            );
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern nint FindWindow(string cls, string title);

    [DllImport("user32")]
    static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [DllImport("user32")]
    static extern bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    static async Task ApproveFixtureDialog()
    {
        var start = Stopwatch.StartNew();
        while (start.Elapsed < TimeSpan.FromSeconds(20))
        {
            var hwnd = FindWindow("#32770", "Browser sign-in");
            if (
                hwnd != 0
                && GetWindowThreadProcessId(hwnd, out var pid) != 0
                && pid == Environment.ProcessId
            )
            {
                PostMessage(hwnd, 0x111, 6, 0);
                return; // IDYES on this test process's consent prompt
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("Sign-in popup did not ask for operator approval.");
    }

    [DllImport("user32")]
    static extern bool SetCursorPos(int x, int y);

    [DllImport("user32")]
    static extern void mouse_event(uint flags, int x, int y, uint data, nuint extra);

    [DllImport("user32")]
    static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    static void PointAt(BrowserTile tile, double x, double y, bool click)
    {
        var pixel = tile.View.PointToScreen(
            new Point(tile.View.ActualWidth * x, tile.View.ActualHeight * y)
        );
        SetCursorPos((int)Math.Round(pixel.X), (int)Math.Round(pixel.Y));
        if (click)
        {
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
        }
    }

    static async Task CheckDesktop(BrowserTile tile, bool pointer = true)
    {
        var core = tile.Core!;
        var v = tile.Model.Viewport;
        var expected = new[] { v.Width, v.Height, v.Width, v.Height, 1, v.Width >= 1200 ? 1 : 0 };
        var deadline = Stopwatch.StartNew();
        string metrics = "";
        bool matched = false;
        while (deadline.Elapsed.TotalSeconds < 8)
        {
            metrics = await core.ExecuteScriptAsync(
                "[innerWidth,innerHeight,screen.width,screen.height,devicePixelRatio,+matchMedia('(min-width:1200px)').matches]"
            );
            var actual = JsonSerializer.Deserialize<double[]>(metrics);
            matched =
                actual?.Length == expected.Length
                && actual
                    .Select((n, i) => Math.Abs(n - expected[i]) < (i == 4 ? .00001 : .001))
                    .All(ok => ok);
            if (matched)
                break;
            await Task.Delay(100);
        }
        Check(matched, "desktop metrics " + metrics);
        Check(
            tile.View.ActualWidth <= tile.Surface.ActualWidth + 1
                && tile.View.ActualHeight <= tile.Surface.ActualHeight + 1,
            "fitted browser stays within physical tile"
        );
        if (!pointer)
            return;
        Window.GetWindow(tile.Surface)!.Activate();
        tile.View.Focus();
        await core.ExecuteScriptAsync("window.hit=null");
        var start = tile.View.PointToScreen(new Point(0, 0));
        var end = tile.View.PointToScreen(new Point(tile.View.ActualWidth, tile.View.ActualHeight));
        int px = (int)Math.Round(start.X + 0.875 * (end.X - start.X));
        int py = (int)Math.Round(start.Y + 0.875 * (end.Y - start.Y));
        SetCursorPos(px, py);
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        await Task.Delay(250);
        string hit = await core.ExecuteScriptAsync("window.hit");
        Console.WriteLine($"Pointer at {px},{py} inside {start}..{end}: {hit}");
        var coords = JsonSerializer.Deserialize<double[]>(hit);
        Check(
            coords?.Length == 2
                && Math.Abs(coords[0] - (px - start.X) * v.Width / (end.X - start.X))
                    < 1.5 * v.Width / (end.X - start.X)
                && Math.Abs(coords[1] - (py - start.Y) * v.Height / (end.Y - start.Y))
                    < 1.5 * v.Height / (end.Y - start.Y),
            "native pointer reaches logical corner"
        );
    }

    static async Task Exercise()
    {
        var owner = new Window { Width = 800, Height = 600 };
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Rows = 3 };
        owner.Content = grid;
        owner.Show();
        using var browserData = new ScratchProfile();
        var session = new BrowserSession(owner, browserData.Path);
        var tiles = new List<BrowserTile>();
        try
        {
            for (int i = 0; i < 9; i++)
            {
                var model = new Panel
                {
                    Home = i,
                    Slot = i,
                    Name = $"Fixture {i}",
                    Viewport = new() { Mode = ViewportMode.Native },
                    StartupUrl = $"http://127.0.0.1:8765/?panel={i}",
                    Zoom =
                        i == 0 ? .75
                        : i == 1 ? 1.25
                        : 1,
                };
                var t = new BrowserTile(model, session, () => { }, () => { }, (_, _) => { });
                tiles.Add(t);
                grid.Children.Add(t.Surface);
            }
            await Task.WhenAll(tiles.Select(t => t.Start()));
            await Until(() => tiles.All(t => t.State == "Loaded"));
            Check(
                tiles.Select(t => t.Core).Distinct().Count() == 9,
                "nine independently navigated WebViews"
            );
            var a = tiles[0];
            var b = tiles[1];
            var width = b.Surface.ActualWidth;
            var stamp = await b.Core!.ExecuteScriptAsync("window.instance");
            var bView = b.View;
            Check(Math.Abs(bView.ZoomFactor - 1.25) < .001, "independent zoom");
            owner.Activate();
            a.View.Focus();
            await a.Core!.CallDevToolsProtocolMethodAsync("Page.bringToFront", "{}");
            await ClickFixture(a.Core, "full");
            Console.WriteLine(
                "Fullscreen fixture "
                    + await a.Core.ExecuteScriptAsync(
                        "({focused:document.hasFocus(), enabled:document.fullscreenEnabled, active:!!document.fullscreenElement, error:window.fullError||null})"
                    )
            );
            await Until(() => a.WebsiteFullscreen);
            Check(
                !b.WebsiteFullscreen && b.Surface.ActualWidth == width,
                "HTML fullscreen is contained"
            );
            await a.ExitWebsite();
            await Until(() => !a.WebsiteFullscreen);
            await a.Core.ExecuteScriptAsync("localStorage.setItem('ddc-fixture','test marker')");
            var approve = Task.Run(ApproveFixtureDialog);
            await ClickFixture(a.Core, "popup");
            await approve;
            await Until(() =>
                owner.OwnedWindows.Cast<Window>().Any(w => w.Title.EndsWith("127.0.0.1"))
            );
            var popup = owner.OwnedWindows.Cast<Window>().Single();
            var popupView = (WebView2)popup.Content;
            await Until(() => popupView.CoreWebView2.Source.Contains("signin=1"));
            Check(
                await popupView.CoreWebView2.ExecuteScriptAsync(
                    "localStorage.getItem('ddc-fixture')"
                ) == "\"test marker\"",
                "approved popup reuses fixture identity on operator window"
            );
            popup.Close();
            a.Go("http://127.0.0.1:8765/?panel=updated");
            await Until(() => a.State == "Loaded" && a.Core.Source.EndsWith("updated"));
            Check(
                await b.Core.ExecuteScriptAsync("window.instance") == stamp,
                "neighbor retains its document"
            );
            Check(
                !a.Core.Settings.IsWebMessageEnabled && !a.Core.Settings.AreHostObjectsAllowed,
                "page bridge disabled"
            );
            var displays = Displays.Read();
            Check(displays.Count > 0, "Windows display enumeration");
            Console.WriteLine("Unique display targets: " + displays.Count(d => d.Unique));
            // Only test-fixture pages occupy this explicitly invoked test window.
            foreach (var t in tiles)
                t.Dispose();
            tiles.Clear();
            grid.Children.Clear();
            var target = displays.First(d => d.Primary);
            var profile = new Profile();
            profile.Resize(new(3, 3));
            for (int i = 0; i < 9; i++)
                profile.Panels.Add(
                    new Ddc.Panel
                    {
                        Slot = i,
                        Home = i,
                        Name = $"Tile {i}",
                        StartupUrl = $"http://127.0.0.1:8765/?panel={i}&desktop=1",
                    }
                );
            bool pausedForPlacement = false;
            var wall = new Wall(
                profile,
                target,
                session,
                () => { },
                _ => { },
                () => pausedForPlacement = true
            );
            try
            {
                wall.Present();
                await Until(() => Enumerable.Range(0, 9).All(i => wall.At(i)?.State == "Loaded"));
                var first = wall.At(0)!;
                string instance = await first.Core!.ExecuteScriptAsync("window.instance");
                await CheckDesktop(first);
                await first.Core.ExecuteScriptAsync("corner.dataset.action='full'");
                await CheckDesktop(first);
                await Until(() => first.WebsiteFullscreen);
                await CheckDesktop(first, false);
                Check(
                    !wall.At(1)!.WebsiteFullscreen && wall.FocusSlot == null,
                    "virtual HTML fullscreen stays scoped"
                );
                await first.ExitWebsite();
                await Until(() => !first.WebsiteFullscreen);
                await first.Core.ExecuteScriptAsync("corner.dataset.action=''");
                PointAt(first, .63, .86, true);
                keybd_event(0x41, 0, 0, 0);
                keybd_event(0x41, 0, 2, 0);
                await Task.Delay(150);
                Check(
                    await first.Core.ExecuteScriptAsync("typing.value.toLowerCase()") == "\"a\"",
                    "native keyboard input in virtual desktop"
                );
                PointAt(first, .63, .50, false);
                mouse_event(0x800, 0, 0, unchecked((uint)-120), 0);
                await Task.Delay(350);
                Check(
                    await first.Core.ExecuteScriptAsync("scrollpane.scrollTop>0") == "true",
                    "native wheel scroll in virtual desktop"
                );
                await first.Core.ExecuteScriptAsync("corner.dataset.action='popup'");
                var consent = Task.Run(ApproveFixtureDialog);
                PointAt(first, .875, .875, true);
                await consent;
                await Until(() =>
                    owner.OwnedWindows.Cast<Window>().Any(w => w.Title.EndsWith("127.0.0.1"))
                );
                var signin = owner.OwnedWindows.Cast<Window>().Single();
                Check(
                    await ((WebView2)signin.Content).CoreWebView2.ExecuteScriptAsync(
                        "localStorage.getItem('ddc-fixture')"
                    ) == "\"test marker\"",
                    "virtual panel opens shared sign-in popup"
                );
                signin.Close();
                await first.Core.ExecuteScriptAsync("corner.dataset.action=''");
                var neighbor = wall.At(1)!;
                neighbor.Model.Viewport = new() { Width = 1600, Height = 1000 };
                neighbor.Apply();
                await CheckDesktop(neighbor);
                await CheckDesktop(first, false);
                neighbor.Model.Viewport = new() { Mode = ViewportMode.Native };
                neighbor.Apply();
                for (
                    int i = 0;
                    i < 50 && await neighbor.Core!.ExecuteScriptAsync("innerWidth") == "1600";
                    i++
                )
                    await Task.Delay(100);
                Check(
                    double.Parse(await neighbor.Core!.ExecuteScriptAsync("innerWidth")) < 1000,
                    "native mode clears metrics"
                );
                neighbor.Model.Viewport = new() { Width = 1280, Height = 720 };
                neighbor.Apply();
                await CheckDesktop(neighbor, false);
                first.Model.Zoom = 1.25;
                first.Apply();
                await Task.Delay(250);
                var zoomed = await first.Core.ExecuteScriptAsync(
                    "[innerWidth,innerHeight,screen.width,screen.height,devicePixelRatio]"
                );
                var zoomedValues = JsonSerializer.Deserialize<double[]>(zoomed);
                var zoomedExpected = new[] { 1536.0, 864.0, 1920.0, 1080.0, 1.25 };
                Check(
                    zoomedValues?.Length == zoomedExpected.Length
                        && zoomedValues
                            .Select((n, i) => Math.Abs(n - zoomedExpected[i]) < (i == 4 ? .00001 : .001))
                            .All(ok => ok),
                    "125% browser zoom retains the Full HD screen: " + zoomed
                );
                await CheckDesktop(neighbor, false);
                first.Model.Zoom = 1;
                first.Apply();
                await CheckDesktop(first, false);
                var original = first.Surface.Width;
                var before = first.Model.Clean;
                wall.FocusPanel(0);
                Check(
                    first.Surface.Width > original
                        && wall.At(1)!.Surface.Visibility == Visibility.Collapsed,
                    "display focus resizes existing view"
                );
                await CheckDesktop(first);
                wall.FocusPanel(null);
                Check(
                    first.Surface.Width == original && first.Model.Clean == before,
                    "restore grid and mode"
                );
                profile.Resize(new(2, 2));
                wall.Sync();
                Check(
                    wall.At(8) == null && profile.Panels[8].Slot == null,
                    "deactivate out-of-grid view"
                );
                await CheckDesktop(first);
                profile.Resize(new(3, 3));
                wall.Sync();
                await Until(() => wall.At(8)?.State == "Loaded");
                Check(
                    ReferenceEquals(first, wall.At(0))
                        && await first.Core.ExecuteScriptAsync("window.instance") == instance,
                    "focus and grid reflow preserve live document"
                );
                var resource = first.Core.Environment.CreateWebResourceResponse(
                    null,
                    403,
                    "Forbidden",
                    ""
                );
                first.Core.AddWebResourceRequestedFilter(
                    "*blocked-test*",
                    Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Document
                );
                first.Core.WebResourceRequested += (_, e) =>
                {
                    if (e.Request.Uri.Contains("blocked-test"))
                        e.Response = resource;
                };
                first.Go("http://127.0.0.1:8765/blocked-test");
                await Until(() => first.State == "Navigation Failed");
                Check(first.Health == "Failed" && first.LastHttpStatus == 403,
                    "HTTP denial is reported as failed with its response code");
                Check(wall.At(1)?.Health == "Healthy", "HTTP denial stays within affected panel");
                var tlsDecision =
                    new TaskCompletionSource<CoreWebView2ServerCertificateErrorAction>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                first.Core.ServerCertificateErrorDetected += (_, e) =>
                    tlsDecision.TrySetResult(e.Action);
                first.Go("https://127.0.0.1:8766/");
                Check(
                    await tlsDecision.Task.WaitAsync(TimeSpan.FromSeconds(20))
                        == CoreWebView2ServerCertificateErrorAction.Cancel,
                    "untrusted fixture certificate rejected"
                );
                await Until(() => first.State == "Navigation Failed");
                var retry = Stopwatch.StartNew();
                first.Go("http://127.0.0.1:8765/retry-once?case=" + Guid.NewGuid().ToString("N"));
                await Until(() => first.State == "Navigation Failed");
                await Until(() => first.State == "Loaded");
                Check(
                    retry.Elapsed.TotalSeconds >= 9,
                    "transient GET recovers after server Retry-After"
                );
                await first.Core.ExecuteScriptAsync(
                    "navigator.geolocation.getCurrentPosition(()=>window.geo='allowed',e=>window.geo=e.code)"
                );
                for (
                    int i = 0;
                    i < 100 && await first.Core.ExecuteScriptAsync("window.geo") == "null";
                    i++
                )
                    await Task.Delay(100);
                Check(
                    await first.Core.ExecuteScriptAsync("window.geo") == "1",
                    "geolocation denied"
                );
                // This dedicated environment belongs exclusively to the smoke test's temporary directory.
                var oldBrowser = (int)first.Core.BrowserProcessId;
                using (var process = Process.GetProcessById(oldBrowser))
                {
                    Check(
                        process.ProcessName == "msedgewebview2",
                        "dedicated test browser identified"
                    );
                    process.Kill();
                }
                await Until(() =>
                    wall.At(0) != first
                    && Enumerable.Range(0, 9).All(i => wall.At(i)?.State == "Loaded")
                );
                Check(
                    wall.At(0)!.Core!.BrowserProcessId != oldBrowser,
                    "one shared runtime recovers nine assignments"
                );
                var rendererTile = wall.At(1)!;
                try
                {
                    await rendererTile
                        .Core!.CallDevToolsProtocolMethodAsync("Page.crash", "{}")
                        .WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex)
                    when (ex
                            is TimeoutException
                                or System.Runtime.InteropServices.COMException
                                or InvalidOperationException
                                or ArgumentException
                    ) { }
                await Until(() =>
                    wall.At(1) != rendererTile
                    && Enumerable.Range(0, 9).All(i => wall.At(i)?.State == "Loaded")
                );
                Check(
                    wall.At(1)!.Core!.BrowserProcessId == wall.At(0)!.Core!.BrowserProcessId,
                    "renderer failure recovers in shared environment"
                );
                Check(wall.MatchesTarget([target]), "matched target remains valid");
                Check(!wall.MatchesTarget([]), "missing target requires cleanup");
                var oldTiles = Enumerable.Range(0, 9).Select(i => wall.At(i)!).ToArray();
                Displays.Place(wall, target.Area with { X = target.Area.X + 16 });
                await Until(() => pausedForPlacement);
                Check(
                    !IsWindowVisible(new System.Windows.Interop.WindowInteropHelper(wall).Handle),
                    "unexpected native move hides the presentation window"
                );
                Check(!wall.MatchesTarget([target]), "invalidated wall cannot be reused");
                wall.Close();
                Check(oldTiles.All(tile => tile.Core == null)
                    && Enumerable.Range(0, 9).All(i => wall.At(i) == null)
                    && ((System.Windows.Controls.Canvas)wall.Content).Children.Count == 0,
                    "disconnected wall clears all nine old surfaces and browser handles");
                Check(profile.Panels.Count == 9, "cleanup preserves assignments");
                var resumed = new Wall(profile, target, session, () => { }, _ => { }, () => { });
                try
                {
                    resumed.Present();
                    await Until(() => Enumerable.Range(0, 9).All(i => resumed.At(i)?.State == "Loaded"));
                    Check(Enumerable.Range(0, 9).All(i => resumed.At(i) != oldTiles[i]),
                        "reconnect creates fresh views without duplicates");
                }
                finally { resumed.Close(); }
            }
            finally
            {
                if (wall.IsLoaded)
                    wall.Close();
            }
        }
        finally
        {
            foreach (var t in tiles)
                t.Dispose();
            owner.Close();
        }
    }
}
