using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Ddc;

internal sealed class PreviewSnapshotter
{
    const int GwlExStyle = -20;
    const int WsExToolWindow = 0x00000080;
    const int WsExNoActivate = 0x08000000;
    const int CaptureWidth = 1280;
    const int CaptureHeight = 720;
    const int DecodeWidth = 560;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    readonly BrowserSession session;
    readonly Action onUpdate;
    readonly string cacheDir;
    readonly ConcurrentDictionary<string, BitmapSource> memory = new();
    readonly HashSet<string> freshKeys = [];
    readonly HashSet<string> capturingKeys = [];
    CancellationTokenSource? cts;

    public PreviewSnapshotter(BrowserSession session, Action onUpdate)
    {
        this.session = session;
        this.onUpdate = onUpdate;
        cacheDir = Path.Combine(ConsoleApp.Root, "previews");
    }

    public static string Key(string url, double zoom)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{url.Trim()}|{zoom:0.##}"));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public bool IsBusy
    {
        get
        {
            lock (capturingKeys)
                return capturingKeys.Count > 0;
        }
    }

    public bool IsCapturing(string url, double zoom)
    {
        lock (capturingKeys)
            return capturingKeys.Contains(Key(url, zoom));
    }

    public BitmapSource? TryGet(string url, double zoom)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        string key = Key(url, zoom);
        if (memory.TryGetValue(key, out var cached))
            return cached;
        string path = Path.Combine(cacheDir, key + ".jpg");
        if (!File.Exists(path))
            return null;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
                return null;
            var img = DecodeBitmap(bytes);
            memory[key] = img;
            return img;
        }
        catch
        {
            return null;
        }
    }

    public void StoreLive(string url, double zoom, BitmapSource img, byte[]? jpegBytes = null)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;
        string key = Key(url, zoom);
        memory[key] = img;
        lock (freshKeys)
            freshKeys.Add(key);
        if (jpegBytes is { Length: > 0 })
            _ = SaveDiskAsync(key, jpegBytes);
    }

    public void Invalidate(string url, double zoom)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;
        string key = Key(url, zoom);
        lock (freshKeys)
            freshKeys.Remove(key);
    }

    public void ClearAll()
    {
        Cancel();
        memory.Clear();
        lock (freshKeys)
            freshKeys.Clear();
        try
        {
            if (Directory.Exists(cacheDir))
                Directory.Delete(cacheDir, recursive: true);
        }
        catch { }
    }

    public void Cancel()
    {
        var old = cts;
        cts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
        lock (capturingKeys)
            capturingKeys.Clear();
    }

    public void Refresh(IEnumerable<(string Url, double Zoom)> targets, bool forceRefresh = false)
    {
        if (Environment.GetEnvironmentVariable("DDC_NO_STANDBY_PREVIEW") == "1")
            return;

        var queue = new List<(string Url, double Zoom, string Key)>();
        var seen = new HashSet<string>();
        foreach (var (rawUrl, zoom) in targets)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
                continue;
            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
                continue;
            if (uri.Scheme is not ("http" or "https"))
                continue;
            string url = uri.AbsoluteUri;
            string key = Key(url, zoom);
            if (!seen.Add(key))
                continue;
            bool isFresh;
            lock (freshKeys)
                isFresh = freshKeys.Contains(key);
            if (!forceRefresh && isFresh && memory.ContainsKey(key))
                continue;
            queue.Add((url, zoom, key));
        }

        Cancel();
        if (queue.Count == 0)
            return;

        var localCts = new CancellationTokenSource();
        cts = localCts;
        lock (capturingKeys)
        {
            capturingKeys.Clear();
            foreach (var item in queue)
                capturingKeys.Add(item.Key);
        }
        onUpdate();
        _ = RunBatchAsync(queue, localCts.Token);
    }

    async Task RunBatchAsync(List<(string Url, double Zoom, string Key)> queue, CancellationToken ct)
    {
        WebView2? view = null;
        Window? host = null;
        try
        {
            // Small debounce so rapid layout/profile edits do not thrash WebView2 startup
            await Task.Delay(350, ct);

            var env = await session.Environment();
            ct.ThrowIfCancellationRequested();

            view = new WebView2();
            host = new Window
            {
                Width = CaptureWidth,
                Height = CaptureHeight,
                Left = -32000,
                Top = -32000,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                IsHitTestVisible = false,
                Background = System.Windows.Media.Brushes.Black,
                Content = view,
            };
            host.SourceInitialized += (_, _) =>
            {
                var hwnd = new WindowInteropHelper(host).Handle;
                var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
                SetWindowLongPtr(hwnd, GwlExStyle, (nint)(style | WsExToolWindow | WsExNoActivate));
            };
            host.Show();

            await view.EnsureCoreWebView2Async(env);
            ct.ThrowIfCancellationRequested();

            var core = view.CoreWebView2;
            session.Secure(core, allowPopup: false);
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            core.IsMuted = true;

            foreach (var (url, zoom, key) in queue)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    view.ZoomFactor = Math.Clamp(zoom, 0.25, 3.0);
                    bool loaded = await NavigateWithTimeoutAsync(core, url, TimeSpan.FromSeconds(10), ct);
                    if (loaded && !ct.IsCancellationRequested)
                    {
                        // Let web fonts, CSS transitions, and SPA charts settle before snapshot
                        await Task.Delay(1100, ct);
                        using var ms = new MemoryStream();
                        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
                        if (!ct.IsCancellationRequested && ms.Length > 0)
                        {
                            byte[] bytes = ms.ToArray();
                            var bmp = await Task.Run(() => DecodeBitmap(bytes), ct);
                            if (!ct.IsCancellationRequested)
                            {
                                memory[key] = bmp;
                                lock (freshKeys)
                                    freshKeys.Add(key);
                                _ = SaveDiskAsync(key, bytes);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip unreachable/offline URL cleanly without blocking remaining panels
                }
                finally
                {
                    lock (capturingKeys)
                        capturingKeys.Remove(key);
                    if (!ct.IsCancellationRequested)
                        onUpdate();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            lock (capturingKeys)
                capturingKeys.Clear();
            try { view?.Dispose(); } catch { }
            try { host?.Close(); } catch { }
            if (!ct.IsCancellationRequested)
                onUpdate();
        }
    }

    static async Task<bool> NavigateWithTimeoutAsync(
        CoreWebView2 core,
        string url,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? _, CoreWebView2NavigationCompletedEventArgs e) =>
            tcs.TrySetResult(e.IsSuccess);

        core.NavigationCompleted += OnCompleted;
        try
        {
            core.Navigate(url);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            using var reg = linked.Token.Register(() => tcs.TrySetResult(false));
            bool ok = await tcs.Task;
            if (!ok)
                try { core.Stop(); } catch { }
            return ok;
        }
        finally
        {
            core.NavigationCompleted -= OnCompleted;
        }
    }

    static BitmapImage DecodeBitmap(byte[] bytes)
    {
        using var src = new MemoryStream(bytes);
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.DecodePixelWidth = DecodeWidth;
        img.StreamSource = src;
        img.EndInit();
        img.Freeze();
        return img;
    }

    async Task SaveDiskAsync(string key, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(cacheDir);
            string tmp = Path.Combine(cacheDir, key + ".tmp");
            string dst = Path.Combine(cacheDir, key + ".jpg");
            await File.WriteAllBytesAsync(tmp, bytes);
            File.Move(tmp, dst, overwrite: true);
        }
        catch { }
    }
}
