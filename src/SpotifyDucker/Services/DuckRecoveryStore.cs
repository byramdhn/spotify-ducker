using System.IO;
using System.Text.Json;
using SpotifyDucker.Models;

namespace SpotifyDucker.Services;

/// <summary>
/// Persisted pre-duck volume snapshot so Spotify's Windows Volume Mixer level can be
/// automatically restored after a reboot, crash, or shutdown race.
/// </summary>
public sealed record DuckRecoveryState(float NormalVolume, float DuckedVolume);

public interface IDuckRecoveryStore
{
    DuckRecoveryState? Load();
    void Save(DuckRecoveryState state);
    void Clear();
}

public sealed class FileDuckRecoveryStore : IDuckRecoveryStore
{
    private readonly string _filePath;

    public FileDuckRecoveryStore(string? customPath = null)
    {
        _filePath = customPath ?? Path.Combine(AppSettings.SettingsDirectory, "recovery.json");
    }

    public DuckRecoveryState? Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return null;

            string json = File.ReadAllText(_filePath);
            var state = JsonSerializer.Deserialize<DuckRecoveryState>(json);
            if (state is null || float.IsNaN(state.NormalVolume) || float.IsNaN(state.DuckedVolume))
                return null;

            float normal = Math.Clamp(state.NormalVolume, 0f, 1f);
            float ducked = Math.Clamp(state.DuckedVolume, 0f, 1f);
            if (normal <= 0.01f)
                return null;

            return new DuckRecoveryState(normal, ducked);
        }
        catch
        {
            return null;
        }
    }

    public void Save(DuckRecoveryState state)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = _filePath + ".tmp";
            string json = JsonSerializer.Serialize(new DuckRecoveryState(
                Math.Clamp(state.NormalVolume, 0f, 1f),
                Math.Clamp(state.DuckedVolume, 0f, 1f)));
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _filePath, overwrite: true);
        }
        catch
        {
            // Never disrupt real-time ducking on transient file I/O issues
        }
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
        }
        catch
        {
        }
    }
}
