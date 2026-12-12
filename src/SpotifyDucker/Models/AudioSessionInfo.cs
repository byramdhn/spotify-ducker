namespace SpotifyDucker.Models;

public sealed record AudioSessionInfo(
    int ProcessId,
    string ProcessName,
    string DisplayName,
    float PeakLevel,
    float Volume,
    bool IsMuted,
    bool IsActive,
    bool IsSpotify
);

public sealed record SpotifyTrackInfo(
    bool IsAvailable,
    bool IsPlaying,
    string Title,
    string Artist
)
{
    public static readonly SpotifyTrackInfo Unavailable = new(false, false, string.Empty, string.Empty);

    public string FormattedTrack =>
        string.IsNullOrWhiteSpace(Title)
            ? string.Empty
            : string.IsNullOrWhiteSpace(Artist)
                ? Title
                : $"{Artist} — {Title}";
}
