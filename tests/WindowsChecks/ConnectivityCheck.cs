using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using Ddc;
using Microsoft.Web.WebView2.Core;

namespace WindowsChecks;

internal static class ConnectivityCheck
{
    static async Task Wait(Func<bool> test, string name)
    {
        for (int i = 0; i < 200; i++)
        {
            if (test())
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException(name);
    }

    public static async Task Run()
    {
        var mismatch = CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect;
        const string internalUrl = "https://192.168.1.10:8443/";
        if (!BrowserSession.CanOfferCertificateException(internalUrl, internalUrl, mismatch)
            || BrowserSession.CanOfferCertificateException(internalUrl, "https://192.168.1.11:8443/", mismatch)
            || BrowserSession.CanOfferCertificateException(internalUrl, "https://192.168.1.10:443/", mismatch)
            || BrowserSession.CanOfferCertificateException(null, internalUrl, mismatch)
            || BrowserSession.CanOfferCertificateException("https://example.com/", "https://example.com/", mismatch)
            || BrowserSession.CanOfferCertificateException("https://127.0.0.1/", "https://127.0.0.1/", mismatch)
            || BrowserSession.CanOfferCertificateException(internalUrl, internalUrl, CoreWebView2WebErrorStatus.CertificateExpired)
            || BrowserSession.CanOfferCertificateException(internalUrl, internalUrl, CoreWebView2WebErrorStatus.CertificateIsInvalid))
            throw new Exception("Certificate exception scope regression");
        Console.WriteLine("PASS certificate exception eligibility; other hosts, ports, public sites and other TLS errors denied");
        using var fixture = new PrivateFixture();
        var baseUrl = fixture.Base;
        var redirect = baseUrl + "/redirect?token=fixture-query";
        var root = Directory.CreateTempSubdirectory("ddc-comparison-").FullName;
        var shared = Path.Combine(root, "shared");
        foreach (
            var (label, folder) in new[]
            {
                ("separate", Path.Combine(root, "probe")),
                ("shared", shared),
            }
        )
        {
            var probe = new ProbeWindow(false, folder);
            probe.Show();
            try
            {
                await Wait(() => probe.Browser.CoreWebView2 != null, "standalone runtime startup");
                var core = probe.Browser.CoreWebView2!;
                var completion = new TaskCompletionSource<(bool Success, int Status)>();
                // The test observes completion externally. The stock window installs no navigation policy.
                core.NavigationCompleted += (_, e) =>
                    completion.TrySetResult((e.IsSuccess, e.HttpStatusCode));
                core.Navigate(redirect);
                var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
                if (
                    !result.Success
                    || result.Status != 200
                    || await core.ExecuteScriptAsync("document.title") != "\"Private fixture\""
                )
                    throw new Exception("Standalone HTTP private fixture failed: " + result);
                Console.WriteLine(
                    $"PASS stock WebView2 {label} profile, private HTTP custom port, redirect -> HTTP 200"
                );
            }
            finally
            {
                probe.Close();
            }
        }
        foreach (var mode in new[] { ViewportMode.Native, ViewportMode.VirtualDesktop })
        {
            var owner = new Window { Width = 720, Height = 480 };
            var session = new BrowserSession(owner, shared);
            var model = new Ddc.Panel
            {
                StartupUrl = baseUrl + "/ok",
                HealthProbeUrl = baseUrl + "/health-ok",
                HealthProbeIntervalSeconds = 15,
                Viewport = new() { Mode = mode },
            };
            using var tile = new BrowserTile(model, session, () => { }, () => { }, (_, _) => { });
            owner.Content = tile.Surface;
            owner.Show();
            try
            {
                await tile.Start();
                await Wait(() => tile.State == "Loaded", "private HTTP startup " + mode);
                await Wait(() => tile.ProbeHealth == "Healthy" && tile.LastProbeHttpStatus == 200,
                    "independent HTTP health probe " + mode);
                if (fixture.ProbeReceivedCredentials)
                    throw new Exception("Endpoint health probe forwarded browser credentials");
                if (tile.Health != "Healthy" || tile.LastHttpStatus != 200 || tile.LastSuccess == null)
                    throw new Exception("Successful navigation health metadata missing");
                tile.Model.HealthProbeUrl = baseUrl + "/health-redirect";
                tile.Apply();
                await Wait(() => tile.ProbeHealth == "Failed" && tile.LastProbeHttpStatus == 302,
                    "health probe does not follow redirects " + mode);
                tile.Model.HealthProbeUrl = baseUrl + "/health-fail";
                tile.Apply();
                await Wait(() => tile.ProbeHealth == "Failed" && tile.LastProbeHttpStatus == 503,
                    "failed endpoint health probe " + mode);
                if (tile.Health != "Healthy" || tile.LastHttpStatus != 200)
                    throw new Exception("Endpoint probe failure incorrectly changed browser navigation health");
                tile.Model.HealthProbeUrl = "";
                tile.Apply();
                if (tile.ProbeHealth != "Disabled")
                    throw new Exception("Clearing endpoint URL did not disable probing");
                tile.Model.HealthProbeUrl = baseUrl + "/health-ok";
                tile.Apply();
                await Wait(() => tile.ProbeHealth == "Healthy" && tile.LastProbeHttpStatus == 200,
                    "endpoint health probe recovery " + mode);
                tile.MarkAuth();
                if (tile.Health != "Auth Required")
                    throw new Exception("Authentication-required health state missing");
                tile.MarkAuth();
                if (tile.Health != "Healthy")
                    throw new Exception("Health did not return after authentication cleared");
                using var trace = new NetworkTrace();
                tile.Trace = trace;
                await trace.Attach(tile.Core!, mode.ToString());
                tile.Go(redirect);
                await Wait(
                    () =>
                        trace.Text.Contains("redirect 302")
                        && trace.Text.Contains("complete success=True HTTP=200"),
                    "private HTTP redirect"
                );
                if (
                    trace.Text.Contains("fixture-query")
                    || trace.Text.Contains("secret-path")
                    || trace.Text.Contains(fixture.Address.ToString())
                )
                    throw new Exception("Address not redacted");
                if (await tile.Core!.ExecuteScriptAsync("document.title") != "\"Private fixture\"")
                    throw new Exception("Unexpected document");
                tile.Go(baseUrl + "/slow");
                await Wait(() => tile.State == "Loading", "slow navigation");
                tile.Stop();
                await Wait(() => tile.State == "Stopped", "operator cancellation " + tile.State);
                tile.Go(baseUrl + "/slow");
                await Wait(() => tile.State == "Loading", "second slow navigation");
                tile.Go(baseUrl + "/ok");
                await Wait(() => tile.State == "Loaded", "superseding navigation");
                await Task.Delay(400);
                if (tile.State != "Loaded")
                    throw new Exception("Old completion obscured newest document");
                tile.Go(baseUrl + "/fail");
                await Wait(() => tile.State == "Navigation Failed", "transient failure");
                if (tile.Health != "Retrying" || tile.LastHttpStatus != 503 || !tile.RetryPending)
                    throw new Exception("HTTP 503 retry health was not surfaced");
                int failCount = fixture.FailRequests;
                tile.NotifyNetworkRestored();
                await Task.Delay(1200);
                if (fixture.FailRequests != failCount || !tile.RetryPending)
                    throw new Exception("Network event bypassed the origin's Retry-After delay");
                if (tile.View.Visibility != Visibility.Collapsed)
                    throw new Exception("Failed panel still shows old document");
                tile.Go(baseUrl + "/slow");
                await Wait(() => tile.State == "Loading", "recovery navigation");
                if (tile.View.Visibility != Visibility.Collapsed)
                    throw new Exception("Recovery exposed stale document");
                tile.Go(baseUrl + "/ok");
                await Wait(() => tile.State == "Loaded", "recovered document");
                if (tile.Health != "Healthy" || tile.LastHttpStatus != 200 || tile.RetryPending)
                    throw new Exception("Recovered panel health metadata is incorrect");
                if (tile.View.Visibility != Visibility.Visible)
                    throw new Exception("Recovered document remained hidden");

                // A restored network/address event should accelerate only this panel's
                // already-scheduled transient GET retry, without resetting its retry budget.
                int beforeRecovery = fixture.RecoveryRequests;
                tile.Go(baseUrl + "/recover");
                await Wait(() => tile.State == "Navigation Failed" && tile.RetryPending,
                    $"transient network recovery scheduling {mode} (state={tile.State}, retryPending={tile.RetryPending}, status={tile.LastHttpStatus}, requests={fixture.RecoveryRequests - beforeRecovery})");
                tile.NotifyNetworkRestored();
                await Wait(() => tile.State == "Loaded" && !tile.RetryPending,
                    "network event accelerated per-panel retry " + mode);
                if (fixture.RecoveryRequests - beforeRecovery != 2)
                    throw new Exception("Network recovery did not issue exactly one bounded retry");

                Console.WriteLine($"PASS {mode} failed and recovering panel hides stale content until successful navigation");
                Console.WriteLine($"PASS {mode} network restoration accelerates only the affected panel's scheduled retry");
                tile.Go(baseUrl + "/empty");
                await Task.Delay(900);
                Console.WriteLine($"HTTP 204 observation: mode={mode} state={tile.State}");
                Console.WriteLine(trace.Text);
                Console.WriteLine(
                    $"PASS DDC {mode} shared profile, private HTTP custom port, redirect, operator stop and supersession"
                );
            }
            finally
            {
                owner.Close();
            }
        }
    }

    sealed class PrivateFixture : IDisposable
    {
        public readonly IPAddress Address;
        readonly TcpListener listener;
        readonly CancellationTokenSource stop = new();
        public volatile bool ProbeReceivedCredentials;
    public int RecoveryRequests => Volatile.Read(ref recoveryRequests);
    public int FailRequests => Volatile.Read(ref failRequests);
    int recoveryRequests;
    int failRequests;
        public string Base => $"http://{Address}:{((IPEndPoint)listener.LocalEndpoint).Port}";

        public PrivateFixture()
        {
            Address = NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address)
                .First(a =>
                    a.AddressFamily == AddressFamily.InterNetwork && IsPrivate(a.GetAddressBytes())
                );
            listener = new TcpListener(Address, 0);
            listener.Start();
            _ = Accept(stop.Token);
        }

        static bool IsPrivate(byte[] b) =>
            b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;

        async Task Accept(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(ct);
                    _ = Serve(client, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (SocketException) when (ct.IsCancellationRequested) { }
        }

        async Task Serve(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                if (
                    ((IPEndPoint)client.Client.RemoteEndPoint!).Address != Address
                    && !((IPEndPoint)client.Client.RemoteEndPoint!).Address.Equals(Address)
                )
                    return;
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII);
                    var request = await reader.ReadLineAsync(ct) ?? "";
                    var headers = new List<string>();
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
                        headers.Add(line);
                    var path = request.Split(' ').ElementAtOrDefault(1) ?? "";
                    if (path.StartsWith("/health-", StringComparison.Ordinal)
                        && headers.Any(h => h.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)
                            || h.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)))
                        ProbeReceivedCredentials = true;
                    if (path == "/slow")
                        await Task.Delay(12000, ct);
                    string body = "<title>Private fixture</title>";
                    string status = "200 OK",
                        extra = "";
                    if (path.StartsWith("/redirect?"))
                    {
                        status = "302 Found";
                        extra = "Location: /secret-path?code=fixture-query\r\n";
                        body = "";
                    }
                    if (path == "/health-fail")
                    {
                        status = "503 Service Unavailable";
                        body = "";
                    }
                    if (path == "/health-redirect")
                    {
                        status = "302 Found";
                        extra = "Location: /health-ok\r\n";
                        body = "";
                    }
                    if (path.StartsWith("/health-", StringComparison.Ordinal))
                        extra += "Cache-Control: no-store\r\n";
                    if (path == "/recover")
                    {
                        if (Interlocked.Increment(ref recoveryRequests) % 2 == 1)
                        {
                            status = "503 Service Unavailable";
                            body = "";
                        }
                    }
                    if (path == "/fail")
                    {
                        Interlocked.Increment(ref failRequests);
                        status = "503 Service Unavailable";
                        extra = "Retry-After: 60\r\n";
                        body = "";
                    }
                    if (path == "/empty")
                    {
                        status = "204 No Content";
                        body = "";
                    }
                    var bytes = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\n{extra}Content-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"
                    );
                    await stream.WriteAsync(bytes, ct);
                }
                catch (Exception ex)
                    when (ex is IOException or OperationCanceledException or SocketException) { }
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            stop.Dispose();
        }
    }
}
