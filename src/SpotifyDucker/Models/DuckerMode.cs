namespace SpotifyDucker.Models;

public enum DuckerMode
{
    /// <summary>
    /// Smoothly lowers Spotify volume while editor plays, fades back up after hold delay.
    /// </summary>
    SmoothDuck = 0,

    /// <summary>
    /// Automatically pauses Spotify when editor plays, resumes after hold delay (only if paused by us).
    /// </summary>
    AutoPause = 1,

    /// <summary>
    /// Smoothly fades Spotify down then pauses; resumes and fades smoothly back up after hold delay.
    /// </summary>
    FadeAndPause = 2
}

public enum DuckerPhase
{
    Disabled = 0,
    Idle = 1,
    DuckingOut = 2,
    Ducked = 3,
    Paused = 4,
    Holding = 5,
    FadingIn = 6
}
