namespace SpotifyDucker.Models;

public sealed record DuckerStateSnapshot(
    DuckerPhase Phase,
    bool IsEnabled,
    DuckerMode Mode,
    bool SpotifyDetected,
    float SpotifyCurrentVolume,
    float SpotifyNormalVolume,
    float SpotifyPeakLevel,
    float EditorPeakLevel,
    string? TriggerAppName,
    double HoldRemainingSeconds,
    bool PausedByDucker,
    SpotifyTrackInfo TrackInfo,
    IReadOnlyList<AudioSessionInfo> RunningAudioApps
);
