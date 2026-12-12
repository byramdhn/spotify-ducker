using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpotifyDucker.Models;

public sealed class WatchedAppEntry
{
    public string ProcessPattern { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool IsDefaultPreset { get; set; }
}

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public bool IsEnabled { get; set; } = true;
    public DuckerMode Mode { get; set; } = DuckerMode.SmoothDuck;

    /// <summary>Target Spotify volume when ducked (0.0 to 0.85). Default 15%.</summary>
    public double DuckVolume { get; set; } = 0.15;

    /// <summary>How long (ms) to wait after editor audio stops before restoring Spotify.</summary>
    public int HoldDelayMs { get; set; } = 1200;

    /// <summary>Fade-out duration in ms (when ducking starts).</summary>
    public int FadeOutMs { get; set; } = 180;

    /// <summary>Fade-in duration in ms (when restoring Spotify).</summary>
    public int FadeInMs { get; set; } = 600;

    /// <summary>Audio peak threshold (0.001 to 0.20) to trigger ducking. Default 0.01 (1%).</summary>
    public double AudioThreshold { get; set; } = 0.01;

    /// <summary>When true, ANY non-Spotify app playing audio triggers ducking/pausing.</summary>
    public bool WatchAllOtherApps { get; set; } = false;

    /// <summary>Minimize to system tray when clicking the window close button.</summary>
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>Start minimized in system tray.</summary>
    public bool StartMinimized { get; set; } = false;

    /// <summary>Register Ctrl+Alt+D global hotkey to toggle ducker on/off.</summary>
    public bool EnableGlobalHotkey { get; set; } = true;

    /// <summary>List of watched apps (defaults to popular video editors + custom apps).</summary>
    public List<WatchedAppEntry> WatchedApps { get; set; } = CreateDefaultWatchedApps();

    public static List<WatchedAppEntry> CreateDefaultWatchedApps() =>
    [
        new() { ProcessPattern = "Adobe Premiere Pro", DisplayName = "Adobe Premiere Pro", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "AfterFX", DisplayName = "Adobe After Effects", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "Adobe Audition", DisplayName = "Adobe Audition", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "Adobe Media Encoder", DisplayName = "Adobe Media Encoder", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "Resolve", DisplayName = "DaVinci Resolve", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "CapCut*", DisplayName = "CapCut Desktop", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "vegas*", DisplayName = "VEGAS Pro", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "Wondershare Filmora*", DisplayName = "Wondershare Filmora", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "Filmora*", DisplayName = "Filmora", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "shotcut", DisplayName = "Shotcut", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "kdenlive", DisplayName = "Kdenlive", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "Clipchamp", DisplayName = "Microsoft Clipchamp", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "blender", DisplayName = "Blender", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "AvidMediaComposer", DisplayName = "Avid Media Composer", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "HitFilm*", DisplayName = "HitFilm", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "Camtasia*", DisplayName = "Camtasia", Enabled = true, IsDefaultPreset = true },
        new() { ProcessPattern = "obs64", DisplayName = "OBS Studio", Enabled = false, IsDefaultPreset = true },
        new() { ProcessPattern = "vlc", DisplayName = "VLC Media Player", Enabled = true, IsDefaultPreset = true }
    ];

    public static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpotifyDucker");

    public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");

    public static AppSettings Load(string? customPath = null)
    {
        var path = customPath ?? SettingsFilePath;
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.ClampValues();
                    if (loaded.WatchedApps is null || loaded.WatchedApps.Count == 0)
                    {
                        loaded.WatchedApps = CreateDefaultWatchedApps();
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if corrupted
        }

        return new AppSettings();
    }

    public void Save(string? customPath = null)
    {
        ClampValues();
        var path = customPath ?? SettingsFilePath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }

    public void ClampValues()
    {
        DuckVolume = Math.Clamp(DuckVolume, 0.0, 0.85);
        HoldDelayMs = Math.Clamp(HoldDelayMs, 100, 10000);
        FadeOutMs = Math.Clamp(FadeOutMs, 30, 3000);
        FadeInMs = Math.Clamp(FadeInMs, 50, 5000);
        AudioThreshold = Math.Clamp(AudioThreshold, 0.001, 0.25);
    }

    /// <summary>
    /// Normalizes a process name (strips path and .exe extension).
    /// </summary>
    public static string NormalizeProcessName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        if (trimmed.Contains('\\') || trimmed.Contains('/'))
        {
            trimmed = Path.GetFileName(trimmed);
        }
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }
        return trimmed.Trim();
    }

    /// <summary>
    /// Checks if a process name matches an enabled watched app entry (supports trailing '*' wildcard).
    /// </summary>
    public static bool PatternMatches(string pattern, string processName)
    {
        var normPattern = NormalizeProcessName(pattern);
        var normProc = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(normPattern) || string.IsNullOrEmpty(normProc))
            return false;

        if (normPattern.EndsWith('*'))
        {
            var prefix = normPattern[..^1];
            return normProc.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(normPattern, normProc, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsWatchedApp(string processName, string? displayName = null)
    {
        var normProc = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(normProc)) return false;

        // Never treat Spotify itself as a trigger app!
        if (IsSpotifyProcess(normProc)) return false;

        if (WatchAllOtherApps) return true;

        foreach (var entry in WatchedApps)
        {
            if (!entry.Enabled) continue;
            if (PatternMatches(entry.ProcessPattern, normProc))
                return true;
            if (!string.IsNullOrWhiteSpace(displayName) && PatternMatches(entry.ProcessPattern, displayName))
                return true;
        }

        return false;
    }

    public static bool IsSpotifyProcess(string processName)
    {
        var norm = NormalizeProcessName(processName);
        return string.Equals(norm, "Spotify", StringComparison.OrdinalIgnoreCase);
    }
}
