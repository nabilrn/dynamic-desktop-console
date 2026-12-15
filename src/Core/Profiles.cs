using System.Text.Json;

namespace Ddc;

public sealed class Panel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int? Slot { get; set; }
    public int Home { get; set; }
    public string Name { get; set; } = "";
    public string StartupUrl { get; set; } = "";
    public double Zoom { get; set; } = 1;
    public DesktopViewport Viewport { get; set; } = new();
    public bool Clean { get; set; } = true;
    public int RefreshSeconds { get; set; }
    public string HealthProbeUrl { get; set; } = "";
    public int HealthProbeIntervalSeconds { get; set; } = 30;
}

public sealed class Profile
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Operations wall";
    public string? Target { get; set; }
    public double? Inches { get; set; }
    public bool AutoResume { get; set; }
    public bool AutoStart { get; set; }
    public bool PerformanceMode { get; set; }
    public int RenderScalePercent { get; set; } = 100;
    public int RecycleHours { get; set; }
    public GridSize Layout { get; set; } = new(2, 2);
    public List<Panel> Panels { get; set; } = [];

    public void Resize(GridSize grid)
    {
        if (!GridSize.Presets.Contains(grid))
            throw new InvalidDataException("Unsupported grid.");
        Layout = grid;
        foreach (var p in Panels)
            p.Slot = p.Home < grid.Count ? p.Home : null;
    }

    public void Validate()
    {
        if (
            SchemaVersion != 1
            || Id == Guid.Empty
            || string.IsNullOrWhiteSpace(Name)
            || !GridSize.Presets.Contains(Layout)
            || Inches is <= 0 or > 1000
            || RenderScalePercent is < 50 or > 100
            || RecycleHours is < 0 or > 168
            || Panels is null
            || Panels.Count > 9
        )
            throw new InvalidDataException("Unsupported or invalid profile.");
        HashSet<Guid> ids = [];
        HashSet<int> homes = [];
        foreach (var p in Panels)
        {
            if (p?.Viewport == null)
                throw new InvalidDataException("Missing viewport settings.");
            p.Viewport.Validate();
            if (
                p is null
                || p.Id == Guid.Empty
                || !ids.Add(p.Id)
                || !homes.Add(p.Home)
                || p.Home is < 0 or > 8
                || p.Slot != (p.Home < Layout.Count ? (int?)p.Home : null)
                || !Urls.Startup(p.StartupUrl)
                || !double.IsFinite(p.Zoom)
                || p.Zoom is < 0.5 or > 2
                || p.RefreshSeconds < 0
                || p.RefreshSeconds is > 0 and < 60
                || p.HealthProbeIntervalSeconds is < 15 or > 3600
                || (!string.IsNullOrWhiteSpace(p.HealthProbeUrl) && !Urls.Startup(p.HealthProbeUrl))
            )
                throw new InvalidDataException(
                    "Invalid panel assignment, startup URL, zoom, refresh interval or health probe settings."
                );
        }
    }
}

public static class Urls
{
    static readonly HashSet<string> Sensitive = new(StringComparer.OrdinalIgnoreCase)
    {
        "access_token",
        "id_token",
        "refresh_token",
        "token",
        "password",
        "passwd",
        "api_key",
        "apikey",
        "code",
        "client_secret",
        "signature",
        "sig",
    };

    public static bool Web(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || uri.Scheme == "http")
        && uri.UserInfo.Length == 0
        && uri.Host.Length > 0;

    public static bool Startup(string? value)
    {
        if (!Web(value))
            return false;
        var uri = new Uri(value!);
        return !(uri.Query + "&" + uri.Fragment)
            .Split(['?', '#', '&', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Any(pair => Sensitive.Contains(Uri.UnescapeDataString(pair.Split('=')[0])));
    }
}

public sealed class ProfileStore(string dir)
{
    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    string FileFor(Guid id) => Path.Combine(dir, id.ToString("N") + ".json");

    public IEnumerable<Guid> List() =>
        Directory.Exists(dir)
            ? Directory
                .EnumerateFiles(dir, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(x => Guid.TryParseExact(x, "N", out _))
                .Select(x => Guid.Parse(x!))
                .ToArray()
            : [];

    public Profile Load(Guid id, bool backup = false)
    {
        var json = File.ReadAllText(FileFor(id) + (backup ? ".bak" : ""));
        using var doc = JsonDocument.Parse(json);
        if (
            doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("schemaVersion", out var v)
            || !v.TryGetInt32(out int schema)
            || schema != 1
        )
            throw new InvalidDataException("Unsupported profile version.");
        var profile = JsonSerializer.Deserialize<Profile>(json, Options)
            ?? throw new InvalidDataException("Empty profile.");
        profile.Validate();
        if (profile.Id != id)
            throw new InvalidDataException("Profile identity mismatch.");
        return profile;
    }

    public void Save(Profile p)
    {
        p.Validate();
        Directory.CreateDirectory(dir);
        string path = FileFor(p.Id),
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (File.Exists(path))
            Load(p.Id);
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(p, Options));
            if (File.Exists(path))
                File.Replace(temp, path, path + ".bak");
            else
                File.Move(temp, path);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public void Delete(Guid id)
    {
        File.Delete(FileFor(id));
        File.Delete(FileFor(id) + ".bak");
    }
}
