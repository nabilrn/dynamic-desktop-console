using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Ddc;

// An operator-owned, memory-only observation of one target. Never retain raw CDP payloads.
internal sealed class NetworkTrace : IDisposable
{
    readonly Queue<string> lines = new();
    readonly byte[] salt = RandomNumberGenerator.GetBytes(32);
    readonly List<(
        CoreWebView2DevToolsProtocolEventReceiver Receiver,
        EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> Handler
    )> subscriptions = [];
    readonly HashSet<string> documents = [];
    CoreWebView2? observedCore;
    string? rootFrame;
    bool closed;
    public string Text => string.Join(Environment.NewLine, lines);
    public int Revision { get; private set; }

    public void Add(string line)
    {
        if (closed)
            return;
        if (lines.Count >= 300)
            lines.Dequeue();
        lines.Enqueue($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}");
        Revision++;
    }

    string Alias(string value) =>
        Convert.ToHexString(HMACSHA256.HashData(salt, Encoding.UTF8.GetBytes(value)))[..8];

    public string Address(string? raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url))
            return "<invalid address>";
        if (url.Scheme is not ("https" or "http"))
            return "<non-web address>";
        string kind = "host";
        if (IPAddress.TryParse(url.DnsSafeHost, out var ip))
        {
            var b = ip.GetAddressBytes();
            kind =
                IPAddress.IsLoopback(ip) ? "loopback"
                : b.Length == 4
                && (
                    b[0] == 10
                    || b[0] == 172 && b[1] is >= 16 and <= 31
                    || b[0] == 192 && b[1] == 168
                )
                    ? "private-v4"
                : b.Length == 16 && (b[0] & 0xfe) == 0xfc ? "private-v6"
                : "ip";
        }
        return $"{url.Scheme}://<{kind}-{Alias(url.IdnHost)}>:{url.Port}/<path-{Alias(url.AbsolutePath)}>";
    }

    static string Property(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    static string Code(string str) =>
        Regex.IsMatch(str, @"\A[A-Za-z0-9_:.-]{1,96}\z") ? str : "unavailable";

    public async Task Attach(CoreWebView2 core, string profile)
    {
        Add($"runtime={core.Environment.BrowserVersionString} profile={profile}");
        Add(ProxySettings());
        try
        {
            using var tree = JsonDocument.Parse(
                await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}")
            );
            if (closed)
                return;
            rootFrame = tree
                .RootElement.GetProperty("frameTree")
                .GetProperty("frame")
                .GetProperty("id")
                .GetString();
            Listen("Network.requestWillBeSent", e =>
            {
                if (Property(e, "type") != "Document" || Property(e, "frameId") != rootFrame)
                    return;
                var id = Property(e, "requestId");
                if (documents.Count >= 32)
                    documents.Clear();
                documents.Add(id);
                var url = Address(Property(e.GetProperty("request"), "url"));
                string redirect = e.TryGetProperty("redirectResponse", out var r)
                    ? $"redirect {r.GetProperty("status").GetDouble()} {Address(Property(r, "url"))} -> "
                    : "request ";
                Add($"document {Code(id)} {redirect}{url}");
            });
            Listen("Network.responseReceived", e =>
            {
                var id = Property(e, "requestId");
                if (!documents.Contains(id))
                    return;
                var r = e.GetProperty("response");
                Add(
                    $"document {Code(id)} HTTP {r.GetProperty("status").GetDouble()} {Address(Property(r, "url"))}"
                );
            });
            Listen("Network.loadingFailed", e =>
            {
                var id = Property(e, "requestId");
                var cors = e.TryGetProperty("corsErrorStatus", out var c)
                    ? Property(c, "corsError")
                    : "";
                if (
                    !documents.Remove(id)
                    && !cors.Contains("Network", StringComparison.OrdinalIgnoreCase)
                    && !cors.Contains("AddressSpace", StringComparison.OrdinalIgnoreCase)
                )
                    return;
                Add(
                    $"network {Code(id)} error={Code(Property(e, "errorText"))} canceled={e.TryGetProperty("canceled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True} blocked={Code(Property(e, "blockedReason"))} cors={Code(cors)}"
                );
            });
            Listen("Network.loadingFinished", e => documents.Remove(Property(e, "requestId")));
            observedCore = core;
            await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
            Add("Chromium network observer ready");
        }
        catch (Exception ex)
        {
            Add($"Chromium network observer unavailable ({ex.GetType().Name})");
        }

        void Listen(string name, Action<JsonElement> read)
        {
            var receiver = core.GetDevToolsProtocolEventReceiver(name);
            void Handle(object? s, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
            {
                if (closed)
                    return;
                try
                {
                    using var doc = JsonDocument.Parse(args.ParameterObjectAsJson);
                    read(doc.RootElement);
                }
                catch (Exception ex)
                    when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    Add("Network event incomplete");
                }
            }
            receiver.DevToolsProtocolEventReceived += Handle;
            subscriptions.Add((receiver, Handle));
        }
    }

    static string ProxySettings()
    {
        try
        {
            using var internet = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"
            );
            using var machine = Registry.LocalMachine.OpenSubKey(
                @"Software\Policies\Microsoft\Edge"
            );
            using var user = Registry.CurrentUser.OpenSubKey(@"Software\Policies\Microsoft\Edge");
            string[] names =
            [
                "ProxyMode",
                "ProxySettings",
                "ProxyServer",
                "ProxyPacUrl",
                "ProxyBypassList",
                "LocalNetworkAccessAllowedForUrls",
                "LocalNetworkAccessBlockedForUrls",
                "URLBlocklist",
            ];
            var present = names.Where(n =>
                machine?.GetValue(n) != null
                || user?.GetValue(n) != null
                || HasSubkey(machine, n)
                || HasSubkey(user, n)
            );
            var flags = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")
                ?? "";
            return $"Windows user proxy: manual={Equals(internet?.GetValue("ProxyEnable"), 1)} PAC configured={internet?.GetValue("AutoConfigURL") != null}; Edge policy keys present=[{string.Join(", ", present)}]; environment proxy switch present={flags.Contains("--proxy-", StringComparison.OrdinalIgnoreCase) || flags.Contains("--no-proxy-server", StringComparison.OrdinalIgnoreCase)}. Actual Chromium route unavailable.";
        }
        catch (Exception ex)
        {
            return "Proxy settings unavailable (" + ex.GetType().Name + ")";
        }
        static bool HasSubkey(RegistryKey? parent, string name)
        {
            using var key = parent?.OpenSubKey(name);
            return key != null;
        }
    }

    public async Task ProxyHint(string url)
    {
        if (!Urls.Web(url))
            return;
        try
        {
            var destination = new Uri(url);
            var hint = await Task.Run(() =>
                {
#pragma warning disable SYSLIB0014
                    var proxy = WebRequest.GetSystemWebProxy();
#pragma warning restore SYSLIB0014
                    var endpoint = proxy.GetProxy(destination);
                    return endpoint == null || endpoint == destination
                        ? "DIRECT"
                        : Address(endpoint.AbsoluteUri);
                })
                .WaitAsync(TimeSpan.FromSeconds(5));
            Add(
                $"Windows proxy resolver for {Address(url)}: {hint} (system estimate; Chromium policy may differ)"
            );
        }
        catch (Exception ex)
        {
            Add($"Windows proxy resolver unavailable ({ex.GetType().Name})");
        }
    }

    public void Dispose()
    {
        closed = true;
        foreach (var (receiver, handler) in subscriptions)
            try
            {
                receiver.DevToolsProtocolEventReceived -= handler;
            }
            catch (Exception ex)
                when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException
                ) { }
        subscriptions.Clear();
        if (observedCore != null)
            _ = Disable(observedCore);
        static async Task Disable(CoreWebView2 c)
        {
            try
            {
                await c.CallDevToolsProtocolMethodAsync("Network.disable", "{}");
            }
            catch (Exception) { }
        }
    }
}
