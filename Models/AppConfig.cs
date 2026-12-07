using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniCastPC.Models;

public enum PreferredDisplayMode
{
    Duplicate,
    Extend,
    ExternalOnly
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StreamQualityPreset
{
    UltraFast540p,
    Balanced720p,
    Sharp1080p
}

public readonly record struct PresetSpec(
    StreamQualityPreset Preset,
    string Label,
    string ShortLabel,
    string Description,
    int Width,
    int Height,
    int Fps,
    int BitrateKbps,
    int MaxRateKbps,
    int BufSizeKbps
);

public static class QualityPresets
{
    public static readonly PresetSpec UltraFast = new(
        StreamQualityPreset.UltraFast540p,
        "Ultra-Fast (540p / 30fps • 1.5 Mbps)",
        "Ultra-Fast 540p",
        "Best for older/integrated GPUs & congested 2.4GHz Wi-Fi",
        960, 540, 30, 1500, 1800, 600);

    public static readonly PresetSpec Balanced = new(
        StreamQualityPreset.Balanced720p,
        "Balanced Smooth (720p / 30fps • 2.2 Mbps)",
        "Balanced 720p",
        "Default recommended mode — crisp & smooth over 2.4GHz/5GHz Wi-Fi",
        1280, 720, 30, 2200, 2600, 900);

    public static readonly PresetSpec SharpHd = new(
        StreamQualityPreset.Sharp1080p,
        "Sharp HD (1080p / 30fps • 4.5 Mbps)",
        "Sharp HD 1080p",
        "High detail — best for 5GHz Wi-Fi or wired Ethernet",
        1920, 1080, 30, 4500, 5200, 1800);

    public static PresetSpec Get(StreamQualityPreset preset) => preset switch
    {
        StreamQualityPreset.UltraFast540p => UltraFast,
        StreamQualityPreset.Sharp1080p => SharpHd,
        _ => Balanced
    };

    public static StreamQualityPreset Next(StreamQualityPreset preset) => preset switch
    {
        StreamQualityPreset.UltraFast540p => StreamQualityPreset.Balanced720p,
        StreamQualityPreset.Balanced720p => StreamQualityPreset.Sharp1080p,
        _ => StreamQualityPreset.UltraFast540p
    };
}

public sealed class AppConfig
{
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? Brand { get; set; }
    public string? DeviceAddress { get; set; }
    public string? DeviceIp { get; set; }
    public int DevicePort { get; set; } = 8009;
    public string? MiracastDeviceName { get; set; }
    public string? ModelName { get; set; }
    public string? Protocol { get; set; }

    public bool SupportsGoogleCast { get; set; }
    public bool SupportsMiracast { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DeviceTransport Transport { get; set; } = DeviceTransport.GoogleCast;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public StreamQualityPreset QualityPreset { get; set; } = StreamQualityPreset.Balanced720p;

    public bool AutoConnectOnLaunch { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimizedInTray { get; set; } = false;
    public bool CaptureSystemAudio { get; set; } = true;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PreferredDisplayMode DisplayMode { get; set; } = PreferredDisplayMode.Duplicate;

    [JsonIgnore]
    public bool HasSavedDevice => !string.IsNullOrWhiteSpace(DeviceName);

    [JsonIgnore]
    public bool SupportsBothProtocols => SupportsGoogleCast && SupportsMiracast;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static bool ConfigFileExists()
    {
        string path = GetConfigPath();
        return File.Exists(path);
    }

    public static string GetConfigPath()
    {
        string exeDir = AppContext.BaseDirectory;
        string localPath = Path.Combine(exeDir, "config.json");
        try
        {
            if (File.Exists(localPath)) return localPath;
            string probe = Path.Combine(exeDir, ".write_probe.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return localPath;
        }
        catch
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UniCastPC");
            Directory.CreateDirectory(appDataDir);
            return Path.Combine(appDataDir, "config.json");
        }
    }

    public static AppConfig Load()
    {
        try
        {
            string path = GetConfigPath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    if (cfg.DevicePort <= 0) cfg.DevicePort = 8009;
                    // Backfill protocol support flags for configs migrated from v1
                    if (!cfg.SupportsGoogleCast && !cfg.SupportsMiracast && cfg.HasSavedDevice)
                    {
                        if (cfg.Transport == DeviceTransport.GoogleCast) cfg.SupportsGoogleCast = true;
                        else if (cfg.Transport == DeviceTransport.Miracast) cfg.SupportsMiracast = true;
                    }
                    return cfg;
                }
            }
        }
        catch { }
        return new AppConfig();
    }

    public void Save()
    {
        string path = GetConfigPath();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
