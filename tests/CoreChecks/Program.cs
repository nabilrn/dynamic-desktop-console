using System.Text.Json;
using Ddc;

static void Check(bool value, string label)
{
    if (!value)
        throw new InvalidOperationException(label);
}
var random = new Random(17);
foreach (var grid in GridSize.Presets)
    for (int i = 0; i < 1000; i++)
    {
        var screen = new Bounds(
            random.Next(-5000, 5000),
            random.Next(-3000, 3000),
            random.Next(3, 8000),
            random.Next(3, 8000)
        );
        long area = 0;
        for (int s = 0; s < grid.Count; s++)
        {
            var tile = grid.Tile(screen, s);
            Check(tile.Width > 0 && tile.Height > 0, "positive bounds");
            Check(
                tile.X
                    == (
                        s % grid.Columns == 0
                            ? screen.X
                            : grid.Tile(screen, s - 1).X + grid.Tile(screen, s - 1).Width
                    ),
                "horizontal seam"
            );
            Check(
                tile.Y
                    == (
                        s < grid.Columns
                            ? screen.Y
                            : grid.Tile(screen, s - grid.Columns).Y
                                + grid.Tile(screen, s - grid.Columns).Height
                    ),
                "vertical seam"
            );
            area += (long)tile.Width * tile.Height;
        }
        Check(area == (long)screen.Width * screen.Height, "full coverage");
    }
foreach (
    string bad in new[]
    {
        "file:///c:/temp/a",
        "javascript:alert(1)",
        "https://someone@example.com",
        "https://example.com/?%74oken=x",
        "https://example.com/#access_token=x",
        "data:,a",
        " ",
    }
)
    Check(!Urls.Startup(bad), "rejected URL");
Check(Urls.Startup("https://example.com/chart?range=24h"), "ordinary URL");
var desktop = new DesktopViewport();
foreach (var dpi in new[] { 1.0, 1.25, 1.5, 2.0 })
foreach (var screen in new[] { new Bounds(0, 0, 3840, 2160), new Bounds(-1920, 0, 1920, 1080) })
foreach (var grid in new[] { new GridSize(2, 2), new GridSize(3, 3) })
{
    var tile = grid.Tile(screen, 0);
    double fit = desktop.Scale(tile.Width, tile.Height);
    double dipWidth = desktop.Width * fit / dpi,
        dipHeight = desktop.Height * fit / dpi;
    Check(
        Math.Abs(dipWidth * dpi - tile.Width) < 1.01
            && Math.Abs(dipHeight * dpi - tile.Height) < 1.01,
        "desktop fits 4K/FHD at host DPI"
    );
}
Check(desktop.Scale(960, 540) == .5 && desktop.Scale(1920, 1080) == 1, "default Full HD scale");
Check((desktop with { Fit = ViewportFit.ShrinkOnly }).Scale(3840, 2160) == 1, "shrink-only cap");
var budget = new RetryBudget();
foreach (var sec in new[] { 5, 15, 30, 60, 120 })
{
    var value = budget.Next()?.TotalSeconds;
    Check(value >= sec * 0.8 && value <= sec * 1.2, "retry interval");
}
Check(budget.Next() == null, "retry cap");
budget.Reset();
Check(budget.Attempts == 0, "retry reset");
var temp = Directory.CreateTempSubdirectory();
try
{
    var store = new ProfileStore(temp.FullName);
    var p = new Profile();
    p.Panels.Add(
        new()
        {
            Home = 8,
            StartupUrl = "https://example.com",
            Zoom = .75,
        }
    );
    p.Panels[0].Viewport = new()
    {
        Width = 1536,
        Height = 960,
        Fit = ViewportFit.ShrinkOnly,
    };
    p.Panels[0].HealthProbeUrl = "https://example.com/health";
    p.Panels[0].HealthProbeIntervalSeconds = 45;
    p.Resize(new(3, 3));
    p.Validate();
    p.Resize(new(2, 2));
    Check(p.Panels.Single().Slot == null, "dormant assignment");
    store.Save(p);
    p = store.Load(p.Id);
    Check(
        p.Panels[0].Viewport
            == new DesktopViewport
            {
                Width = 1536,
                Height = 960,
                Fit = ViewportFit.ShrinkOnly,
            },
        "custom viewport roundtrip"
    );
    Check(p.Panels[0].HealthProbeUrl == "https://example.com/health"
        && p.Panels[0].HealthProbeIntervalSeconds == 45,
        "health probe settings roundtrip");
    p.Resize(new(3, 3));
    Check(p.Panels.Single().Slot == 8, "restore slot");
    store.Save(p);
    Check(store.Load(p.Id, true).Layout == new GridSize(2, 2), "last known good");
    var file = Directory.GetFiles(temp.FullName, "*.json").Single();
    var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
    legacy["panels"]![0]!.AsObject().Remove("viewport");
    File.WriteAllText(file, legacy.ToJsonString());
    Check(
        store.Load(p.Id).Panels.Single().Viewport == new DesktopViewport(),
        "legacy profile defaults to a Full HD virtual desktop"
    );
    var legacyPanel = legacy["panels"]![0]!.AsObject();
    legacyPanel.Remove("healthProbeUrl");
    legacyPanel.Remove("healthProbeIntervalSeconds");
    File.WriteAllText(file, legacy.ToJsonString());
    Check(store.Load(p.Id).Panels.Single().HealthProbeUrl == ""
        && store.Load(p.Id).Panels.Single().HealthProbeIntervalSeconds == 30,
        "legacy profile defaults to disabled probe with 30-second interval");
    foreach (var bad in new[] { "{", "{\"schemaVersion\":2}", "{}" })
    {
        File.WriteAllText(file, bad);
        try
        {
            store.Save(p);
            throw new Exception("unexpected overwrite");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException) { }
        Check(File.ReadAllText(file) == bad, "preserve unreadable file");
    }
    var probePanel = new Panel { Home = 0, Slot = 0, StartupUrl = "https://example.com" };
    var probeProfile = new Profile { Panels = [probePanel] };
    probePanel.HealthProbeUrl = "https://example.com/health?token=secret";
    try
    {
        probeProfile.Validate();
        throw new Exception("sensitive health probe URL accepted");
    }
    catch (InvalidDataException) { }
    probePanel.HealthProbeUrl = "https://example.com/health";
    probePanel.HealthProbeIntervalSeconds = 5;
    try
    {
        probeProfile.Validate();
        throw new Exception("short health probe interval accepted");
    }
    catch (InvalidDataException) { }
    p.Panels.Add(p.Panels[0]);
    try
    {
        p.Validate();
        throw new Exception("duplicate accepted");
    }
    catch (InvalidDataException) { }

    // High-FPS and RenderScale effective resolution checks
    var uhd = new DesktopViewport { Width = 3840, Height = 2160 };
    Check(uhd.EffectiveSize(1920, 1080, false, 100) == (3840, 2160), "standard mode preserves logical resolution");
    Check(uhd.EffectiveSize(1920, 1080, true, 100) == (1920, 1080), "high-FPS caps 4K desktop to 1:1 4K quadrant");
    Check(uhd.EffectiveSize(1920, 1080, true, 75) == (1440, 810), "75% render scale reduces 4K quadrant to 1440x810");
    Check(uhd.EffectiveSize(1280, 720, true, 67) == (1280, 720), "3x3 4K tile never drops below 1280x720 sharpness floor");
    Check(uhd.EffectiveSize(960, 540, true, 100) == (1280, 720), "high-FPS respects 1280x720 desktop breakpoint floor");
    var perfProfile = new Profile { Name = "Perf", PerformanceMode = true, RenderScalePercent = 75, RecycleHours = 6 };
    store.Save(perfProfile);
    var loadedPerf = store.Load(perfProfile.Id);
    Check(loadedPerf.PerformanceMode && loadedPerf.RenderScalePercent == 75 && loadedPerf.RecycleHours == 6,
        "performanceMode, renderScalePercent, and recycleHours persist in saved profiles");
    perfProfile.RenderScalePercent = 30;
    try
    {
        perfProfile.Validate();
        throw new Exception("too-low renderScalePercent accepted");
    }
    catch (InvalidDataException) { }
    perfProfile.RenderScalePercent = 100;
    perfProfile.RecycleHours = -1;
    try
    {
        perfProfile.Validate();
        throw new Exception("negative recycleHours accepted");
    }
    catch (InvalidDataException) { }
}
finally
{
    temp.Delete(true);
}
Console.WriteLine(
    "Passed 7,000 geometry cases, URL policy, bounded retry, dormant slots, backup and corruption checks."
);
