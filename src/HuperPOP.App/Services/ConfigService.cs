using System.IO;
using System.Text.Json;
using HuperPOP.Core.Config;

namespace HuperPOP.App.Services;

public sealed class ConfigService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _configPath;
    private readonly FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;

    public HuperConfig Current { get; private set; }
    public string ConfigPath => _configPath;

    public event Action<HuperConfig>? ConfigChanged;

    public ConfigService(string? overridePath = null, string? sandboxPrefix = null)
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "HuperPOP");
        Directory.CreateDirectory(dir);
        _configPath = overridePath ?? Path.Combine(dir, "config.json");

        Current = LoadOrCreateDefault(sandboxPrefix);

        string? watchDir = Path.GetDirectoryName(_configPath);
        string fileName = Path.GetFileName(_configPath);
        if (!string.IsNullOrEmpty(watchDir) && Directory.Exists(watchDir))
        {
            _watcher = new FileSystemWatcher(watchDir, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnFileEvent;
            _watcher.Created += OnFileEvent;
        }
    }

    public void Save(HuperConfig config)
    {
        Current = config;
        try
        {
            string json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(_configPath, json);
        }
        catch
        {
        }
        ConfigChanged?.Invoke(Current);
    }

    private HuperConfig LoadOrCreateDefault(string? sandboxPrefix)
    {
        HuperConfig cfg;
        if (File.Exists(_configPath))
        {
            try
            {
                string json = File.ReadAllText(_configPath);
                cfg = JsonSerializer.Deserialize<HuperConfig>(json, JsonOptions) ?? new HuperConfig();
                using var doc = JsonDocument.Parse(json);
                int ver = doc.RootElement.TryGetProperty("configVersion", out var vp) &&
                          vp.ValueKind == JsonValueKind.Number
                    ? vp.GetInt32()
                    : 1;
                if (ver < 8)
                {
                    cfg = cfg with
                    {
                        ConfigVersion = 8,
                        GapsIn = ver < 2 ? 0 : cfg.GapsIn,
                        GapsOut = ver < 2 ? 0 : cfg.GapsOut,
                        WheelScrollStepPx = ver < 5 ? 180 : cfg.WheelScrollStepPx,
                        ScrollMagnetThresholdPx = ver < 6 ? 140 : cfg.ScrollMagnetThresholdPx,
                        ScrollMagnetStiffness = ver < 7 ? 420.0 : cfg.ScrollMagnetStiffness,
                        ScrollMagnetDelayMs = ver < 7 ? 75 : cfg.ScrollMagnetDelayMs,
                        SpringStiffness = 780.0,
                        SpringDamping = 56.0,
                        ScrollSpringStiffness = ver < 5 ? 130.0 : cfg.ScrollSpringStiffness,
                        ScrollSpringDamping = ver < 5 ? 22.8 : cfg.ScrollSpringDamping,
                        AnimationMode = ver < 5 ? AnimationMode.Spring : cfg.AnimationMode,
                        EnableActiveWindowBorder = ver < 5 ? true : cfg.EnableActiveWindowBorder,
                        EnableFocusFollowsMouse = ver < 3 ? true : cfg.EnableFocusFollowsMouse
                    };
                    File.WriteAllText(_configPath, JsonSerializer.Serialize(cfg, JsonOptions));
                }
            }
            catch
            {
                cfg = new HuperConfig();
            }
        }
        else
        {
            cfg = new HuperConfig();
            try
            {
                File.WriteAllText(_configPath, JsonSerializer.Serialize(cfg, JsonOptions));
            }
            catch
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(sandboxPrefix))
        {
            cfg = cfg with { SandboxTitlePrefix = sandboxPrefix };
        }

        return cfg;
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(_ =>
        {
            try
            {
                if (!File.Exists(_configPath)) return;
                string json = File.ReadAllText(_configPath);
                var loaded = JsonSerializer.Deserialize<HuperConfig>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (!string.IsNullOrWhiteSpace(Current.SandboxTitlePrefix))
                    {
                        loaded = loaded with { SandboxTitlePrefix = Current.SandboxTitlePrefix };
                    }
                    Current = loaded;
                    ConfigChanged?.Invoke(Current);
                }
            }
            catch
            {
            }
        }, null, 200, Timeout.Infinite);
    }

    public void Dispose()
    {
        _debounceTimer?.Dispose();
        _watcher?.Dispose();
    }
}
