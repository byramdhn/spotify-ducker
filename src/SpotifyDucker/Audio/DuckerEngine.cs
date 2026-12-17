using SpotifyDucker.Models;
using SpotifyDucker.Services;

namespace SpotifyDucker.Audio;

/// <summary>
/// Core real-time ducking and auto-pause state machine.
/// Runs on a background loop (50ms tick) or deterministically via Tick(deltaMs) in unit tests.
/// </summary>
public sealed class DuckerEngine : IDisposable
{
    private readonly IAudioSessionBackend _audioBackend;
    private readonly ISpotifyMediaController _mediaController;
    private readonly IDuckRecoveryStore? _recoveryStore;
    private readonly object _lock = new();

    private AppSettings _settings;
    private DuckerPhase _phase = DuckerPhase.Idle;

    // Volume tracking
    private float _normalVolume = 1.0f;
    private float _currentAppliedVolume = 1.0f;
    private float _fadeStartVolume = 1.0f;
    private float _fadeTargetVolume = 1.0f;
    private double _fadeElapsedMs;
    private double _fadeDurationMs;
    private bool _lastSetVolumeSucceeded;

    // Crash / reboot / Spotify-exit recovery tracking
    private DuckRecoveryState? _pendingRecovery;
    private bool _hasSavedRecovery;
    private float _savedRecoveryDuckedVolume = -1f;

    // Trigger & hold timing
    private double _triggerConfirmMs;
    private double _holdElapsedMs;
    private bool _pausedByDucker;
    private bool _pendingPauseAfterFade;
    private string? _lastTriggerApp;

    // Periodic GSMTC track info refresh (every 750ms to keep CPU tiny)
    private double _trackInfoRefreshAccMs = 1000;
    private SpotifyTrackInfo _cachedTrackInfo = SpotifyTrackInfo.Unavailable;

    // Background polling loop
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _disposed;

    public event Action<DuckerStateSnapshot>? StateUpdated;

    public DuckerStateSnapshot LatestSnapshot { get; private set; }

    public DuckerEngine(
        IAudioSessionBackend audioBackend,
        ISpotifyMediaController mediaController,
        AppSettings settings,
        IDuckRecoveryStore? recoveryStore = null)
    {
        _audioBackend = audioBackend;
        _mediaController = mediaController;
        _settings = settings;
        _recoveryStore = recoveryStore;
        _pendingRecovery = recoveryStore?.Load();
        if (_pendingRecovery is not null)
        {
            _normalVolume = _pendingRecovery.NormalVolume;
            _hasSavedRecovery = true;
            _savedRecoveryDuckedVolume = _pendingRecovery.DuckedVolume;
        }
        _phase = settings.IsEnabled ? DuckerPhase.Idle : DuckerPhase.Disabled;
        LatestSnapshot = new DuckerStateSnapshot(
            Phase: _phase,
            IsEnabled: settings.IsEnabled,
            Mode: settings.Mode,
            SpotifyDetected: false,
            SpotifyCurrentVolume: 1f,
            SpotifyNormalVolume: _normalVolume,
            SpotifyPeakLevel: 0f,
            EditorPeakLevel: 0f,
            TriggerAppName: null,
            HoldRemainingSeconds: 0,
            PausedByDucker: false,
            TrackInfo: SpotifyTrackInfo.Unavailable,
            RunningAudioApps: Array.Empty<AudioSessionInfo>());
    }

    public AppSettings Settings
    {
        get { lock (_lock) return _settings; }
    }

    public void UpdateSettings(Action<AppSettings> mutator, bool save = true)
    {
        bool restoreNeeded = false;
        bool resetToDefault100 = false;
        lock (_lock)
        {
            bool wasEnabled = _settings.IsEnabled;
            var oldMode = _settings.Mode;
            mutator(_settings);
            _settings.ClampValues();

            if (wasEnabled && !_settings.IsEnabled)
            {
                restoreNeeded = true;
                resetToDefault100 = true;
                _phase = DuckerPhase.Disabled;
            }
            else if (!wasEnabled && _settings.IsEnabled)
            {
                _phase = DuckerPhase.Idle;
                _triggerConfirmMs = 0;
                _holdElapsedMs = 0;
            }
            else if (oldMode != _settings.Mode && _phase != DuckerPhase.Idle && _phase != DuckerPhase.Disabled)
            {
                // Switching mode mid-duck: cleanly restore first, next tick re-evaluates in new mode
                restoreNeeded = true;
                _phase = DuckerPhase.Idle;
            }

            if (save)
            {
                try { _settings.Save(); } catch { }
            }
        }

        if (restoreNeeded)
        {
            RestoreSpotifyImmediately(resetToDefault100: resetToDefault100);
        }
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _loopTask = Task.Run(async () =>
        {
            const int tickMs = 50;
            long lastTick = Environment.TickCount64;

            while (!token.IsCancellationRequested)
            {
                long now = Environment.TickCount64;
                double deltaMs = Math.Clamp(now - lastTick, 5, 250);
                lastTick = now;

                try
                {
                    var snapshot = Tick(deltaMs);
                    StateUpdated?.Invoke(snapshot);
                }
                catch
                {
                    // Never crash background loop on transient OS audio changes
                }

                try
                {
                    await Task.Delay(tickMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, token);
    }

    public void StopAndRestore()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            try { _loopTask?.Wait(500); } catch { }
            _cts.Dispose();
            _cts = null;
            _loopTask = null;
        }

        RestoreSpotifyImmediately(resetToDefault100: true);
    }

    public void RestoreSpotifyImmediately(bool forceFullIfStuck = false, bool resetToDefault100 = false)
    {
        lock (_lock)
        {
            if (resetToDefault100)
            {
                _normalVolume = 1.0f;
            }
            else
            {
                if (_pendingRecovery is not null && _pendingRecovery.NormalVolume > _normalVolume)
                {
                    _normalVolume = _pendingRecovery.NormalVolume;
                }

                if (forceFullIfStuck && _normalVolume <= (float)_settings.DuckVolume + 0.02f)
                {
                    _normalVolume = 1.0f;
                }
            }

            bool shouldRestoreVol = resetToDefault100
                || forceFullIfStuck
                || _hasSavedRecovery
                || _pendingRecovery is not null
                || _phase is DuckerPhase.DuckingOut or DuckerPhase.Ducked or DuckerPhase.Holding or DuckerPhase.FadingIn or DuckerPhase.Paused;

            if (shouldRestoreVol || Math.Abs(_currentAppliedVolume - _normalVolume) > 0.01f)
            {
                if (_normalVolume > 0.001f)
                {
                    bool restored = _audioBackend.SetSpotifyVolume(_normalVolume);
                    _lastSetVolumeSucceeded = restored;
                    if (restored)
                    {
                        _currentAppliedVolume = _normalVolume;
                        ClearRecoveryState();
                    }
                    else if (_hasSavedRecovery && _pendingRecovery is null)
                    {
                        // Spotify was already closed (e.g. Windows shutdown race); keep recovery on disk for next launch!
                        _pendingRecovery = new DuckRecoveryState(_normalVolume, Math.Max(0f, _savedRecoveryDuckedVolume));
                    }
                }
            }

            if (_pausedByDucker)
            {
                _mediaController.TryPlay();
                _pausedByDucker = false;
            }

            _holdElapsedMs = 0;
            _triggerConfirmMs = 0;
            _pendingPauseAfterFade = false;
            _lastTriggerApp = null;
            if (_settings.IsEnabled)
                _phase = DuckerPhase.Idle;
            else
                _phase = DuckerPhase.Disabled;
        }
    }

    /// <summary>
    /// Executes one engine tick. Exposed publicly for deterministic unit testing.
    /// </summary>
    public DuckerStateSnapshot Tick(double deltaMs)
    {
        var sessions = _audioBackend.GetSessions();

        lock (_lock)
        {
            // Aggregate Spotify sessions (prefer Active sessions over stale Inactive sessions on other devices)
            bool spotifyDetected = false;
            bool spotifyActiveVolSeen = false;
            float spotifyVolume = _normalVolume;
            float spotifyPeak = 0f;
            bool spotifySessionActive = false;

            // Aggregate watched editor sessions
            float maxWatchedPeak = 0f;
            string? loudestTrigger = null;

            // Deduplicate running non-Spotify apps for the UI picker (highest peak per process)
            var runningByProc = new Dictionary<string, AudioSessionInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (var s in sessions)
            {
                if (s.IsSpotify)
                {
                    if (!spotifyDetected)
                    {
                        spotifyVolume = s.Volume;
                        spotifyDetected = true;
                        spotifyActiveVolSeen = s.IsActive;
                    }
                    else if (s.IsActive && !spotifyActiveVolSeen)
                    {
                        spotifyVolume = s.Volume;
                        spotifyActiveVolSeen = true;
                    }
                    else if (s.IsActive == spotifyActiveVolSeen)
                    {
                        spotifyVolume = Math.Max(spotifyVolume, s.Volume);
                    }
                    spotifyPeak = Math.Max(spotifyPeak, s.PeakLevel);
                    spotifySessionActive |= s.IsActive;
                    continue;
                }

                // Track unique non-Spotify audio sessions for UI list
                if (!runningByProc.TryGetValue(s.ProcessName, out var existing) || s.PeakLevel > existing.PeakLevel)
                {
                    runningByProc[s.ProcessName] = s;
                }

                if (_settings.IsWatchedApp(s.ProcessName, s.DisplayName))
                {
                    if (s.PeakLevel > maxWatchedPeak)
                    {
                        maxWatchedPeak = s.PeakLevel;
                        loudestTrigger = string.IsNullOrWhiteSpace(s.DisplayName) ? s.ProcessName : s.DisplayName;
                    }
                }
            }

            // Refresh GSMTC track info periodically
            _trackInfoRefreshAccMs += deltaMs;
            if (_trackInfoRefreshAccMs >= 750)
            {
                _trackInfoRefreshAccMs = 0;
                _cachedTrackInfo = _mediaController.GetTrackInfo();
            }

            if (!_settings.IsEnabled)
            {
                _phase = DuckerPhase.Disabled;
                if (spotifyDetected)
                {
                    if (_pendingRecovery is not null)
                    {
                        TryApplyPendingRecovery(ref spotifyVolume, editorPlaying: false);
                    }
                    else
                    {
                        _normalVolume = spotifyVolume;
                        _currentAppliedVolume = spotifyVolume;
                    }
                }

                return BuildSnapshot(spotifyDetected, spotifyVolume, spotifyPeak, maxWatchedPeak, null, runningByProc);
            }

            // Determine if watched editor audio is currently above threshold
            float threshold = (float)_settings.AudioThreshold;
            bool editorAboveThreshold = maxWatchedPeak >= threshold;

            // Small confirmation window (45ms) prevents single-sample Windows click glitches,
            // while strong signal (> 2x threshold) triggers immediately.
            bool editorPlaying;
            if (editorAboveThreshold)
            {
                _triggerConfirmMs = maxWatchedPeak >= threshold * 2f ? 50 : _triggerConfirmMs + deltaMs;
                editorPlaying = _triggerConfirmMs >= 45;
                if (!string.IsNullOrEmpty(loudestTrigger))
                    _lastTriggerApp = loudestTrigger;
            }
            else
            {
                _triggerConfirmMs = 0;
                editorPlaying = false;
            }

            // Run state machine
            switch (_phase)
            {
                case DuckerPhase.Disabled:
                    _phase = DuckerPhase.Idle;
                    goto case DuckerPhase.Idle;

                case DuckerPhase.Idle:
                    // Recover Spotify volume first if a previous reboot/crash/exit left it stuck ducked
                    if (spotifyDetected)
                    {
                        if (_pendingRecovery is not null)
                        {
                            TryApplyPendingRecovery(ref spotifyVolume, editorPlaying);
                        }
                        else
                        {
                            // Always track the user's current manual Spotify volume while idle!
                            _normalVolume = spotifyVolume;
                            _currentAppliedVolume = spotifyVolume;
                        }
                    }

                    if (editorPlaying)
                    {
                        BeginDuckOrPause(spotifyDetected, spotifyPeak, spotifySessionActive);
                    }
                    break;

                case DuckerPhase.DuckingOut:
                    if (editorPlaying)
                    {
                        _holdElapsedMs = 0;
                    }
                    AdvanceFade(deltaMs, spotifyDetected);
                    if (_fadeElapsedMs >= _fadeDurationMs)
                    {
                        if (_settings.Mode == DuckerMode.FadeAndPause)
                        {
                            if (_pendingPauseAfterFade)
                            {
                                _pendingPauseAfterFade = false;
                                if (_mediaController.TryPause())
                                {
                                    _pausedByDucker = true;
                                }
                            }
                            _phase = DuckerPhase.Paused;
                        }
                        else
                        {
                            _phase = DuckerPhase.Ducked;
                        }
                    }
                    break;

                case DuckerPhase.Ducked:
                    if (editorPlaying)
                    {
                        _holdElapsedMs = 0;
                        // Keep Spotify at effective duck level if a new Spotify session appeared or DuckVolume changed
                        float target = EffectiveDuckTarget();
                        if (spotifyDetected && Math.Abs(spotifyVolume - target) > 0.02f)
                        {
                            PersistRecoveryIfLowering(target);
                            bool applied = _audioBackend.SetSpotifyVolume(target);
                            _lastSetVolumeSucceeded = applied;
                            if (applied)
                            {
                                _currentAppliedVolume = target;
                            }
                        }
                    }
                    else
                    {
                        _phase = DuckerPhase.Holding;
                        _holdElapsedMs = deltaMs;
                    }
                    break;

                case DuckerPhase.Paused:
                    if (editorPlaying)
                    {
                        _holdElapsedMs = 0;
                    }
                    else
                    {
                        _phase = DuckerPhase.Holding;
                        _holdElapsedMs = deltaMs;
                    }
                    break;

                case DuckerPhase.Holding:
                    if (editorPlaying)
                    {
                        _holdElapsedMs = 0;
                        _phase = (_settings.Mode == DuckerMode.SmoothDuck) ? DuckerPhase.Ducked : DuckerPhase.Paused;
                    }
                    else
                    {
                        _holdElapsedMs += deltaMs;
                        if (_holdElapsedMs >= _settings.HoldDelayMs)
                        {
                            BeginRestore(spotifyDetected);
                        }
                    }
                    break;

                case DuckerPhase.FadingIn:
                    if (editorPlaying)
                    {
                        // User resumed editing mid-fade-in: smoothly duck back down from current volume!
                        _holdElapsedMs = 0;
                        BeginDuckFromCurrent(spotifyDetected, spotifyPeak, spotifySessionActive);
                    }
                    else
                    {
                        AdvanceFade(deltaMs, spotifyDetected);
                        if (_fadeElapsedMs >= _fadeDurationMs)
                        {
                            if (spotifyDetected)
                            {
                                bool restored = _audioBackend.SetSpotifyVolume(_normalVolume);
                                _lastSetVolumeSucceeded = restored;
                                if (restored)
                                {
                                    ClearRecoveryState();
                                }
                            }
                            else if (_hasSavedRecovery)
                            {
                                // Spotify closed while ducked; defer restoration until Spotify reopens
                                _pendingRecovery = new DuckRecoveryState(_normalVolume, Math.Max(0f, _savedRecoveryDuckedVolume));
                            }
                            _currentAppliedVolume = _normalVolume;
                            _lastTriggerApp = null;
                            _phase = DuckerPhase.Idle;
                        }
                    }
                    break;
            }

            float displaySpotifyVol = spotifyDetected
                ? (_phase is DuckerPhase.DuckingOut or DuckerPhase.FadingIn && _lastSetVolumeSucceeded ? _currentAppliedVolume : spotifyVolume)
                : _currentAppliedVolume;

            return BuildSnapshot(spotifyDetected, displaySpotifyVol, spotifyPeak, maxWatchedPeak, _lastTriggerApp, runningByProc);
        }
    }

    private float EffectiveDuckTarget()
    {
        if (_settings.Mode == DuckerMode.FadeAndPause)
            return 0f;
        // Never make Spotify LOUDER than the user's normal listening volume!
        return Math.Min(_normalVolume, (float)_settings.DuckVolume);
    }

    private void BeginDuckOrPause(bool spotifyDetected, float spotifyPeak, bool spotifySessionActive)
    {
        _holdElapsedMs = 0;

        if (_settings.Mode == DuckerMode.AutoPause)
        {
            PauseSpotifyIfPlaying(spotifyPeak, spotifySessionActive);
            _phase = DuckerPhase.Paused;
            return;
        }

        // SmoothDuck or FadeAndPause: fade down from _normalVolume -> EffectiveDuckTarget()
        if (_settings.Mode == DuckerMode.FadeAndPause)
        {
            if (!IsSpotifyCurrentlyPlaying(spotifyPeak, spotifySessionActive))
            {
                // Spotify isn't playing right now; no need to fade volume down or resume it later
                _pausedByDucker = false;
                _pendingPauseAfterFade = false;
                _phase = DuckerPhase.Paused;
                return;
            }
            _pendingPauseAfterFade = true;
        }
        else
        {
            _pendingPauseAfterFade = false;
        }

        float target = EffectiveDuckTarget();
        if (spotifyDetected)
        {
            PersistRecoveryIfLowering(target);
        }

        float fadeFrom = Math.Min(_normalVolume, _currentAppliedVolume);
        StartFade(from: fadeFrom, to: target, durationMs: _settings.FadeOutMs);
        _phase = DuckerPhase.DuckingOut;
        if (spotifyDetected && _fadeDurationMs <= 1)
        {
            _lastSetVolumeSucceeded = _audioBackend.SetSpotifyVolume(_fadeTargetVolume);
            if (_lastSetVolumeSucceeded)
            {
                _currentAppliedVolume = _fadeTargetVolume;
            }
        }
    }

    private void BeginDuckFromCurrent(bool spotifyDetected, float spotifyPeak, bool spotifySessionActive)
    {
        if (_settings.Mode == DuckerMode.AutoPause)
        {
            PauseSpotifyIfPlaying(spotifyPeak, spotifySessionActive);
            _phase = DuckerPhase.Paused;
            return;
        }

        _pendingPauseAfterFade = _settings.Mode == DuckerMode.FadeAndPause;
        float target = EffectiveDuckTarget();
        if (spotifyDetected)
        {
            PersistRecoveryIfLowering(target);
        }

        StartFade(from: _currentAppliedVolume, to: target, durationMs: _settings.FadeOutMs);
        _phase = DuckerPhase.DuckingOut;
        if (spotifyDetected && _fadeDurationMs <= 1)
        {
            _lastSetVolumeSucceeded = _audioBackend.SetSpotifyVolume(_fadeTargetVolume);
            if (_lastSetVolumeSucceeded)
            {
                _currentAppliedVolume = _fadeTargetVolume;
            }
        }
    }

    private void BeginRestore(bool spotifyDetected)
    {
        _holdElapsedMs = 0;

        if (_settings.Mode == DuckerMode.AutoPause)
        {
            if (_pausedByDucker)
            {
                _mediaController.TryPlay();
                _pausedByDucker = false;
            }
            _lastTriggerApp = null;
            _phase = DuckerPhase.Idle;
            return;
        }

        if (_settings.Mode == DuckerMode.FadeAndPause)
        {
            if (_pausedByDucker)
            {
                // Keep volume at 0 while sending Play, then smoothly fade back in!
                if (spotifyDetected)
                {
                    _audioBackend.SetSpotifyVolume(0f);
                }
                _currentAppliedVolume = 0f;
                _mediaController.TryPlay();
                _pausedByDucker = false;
                StartFade(from: 0f, to: _normalVolume, durationMs: _settings.FadeInMs);
                _phase = DuckerPhase.FadingIn;
                return;
            }
            else
            {
                // We never paused Spotify (it was already paused by user); ensure volume is normal
                if (spotifyDetected && (Math.Abs(_currentAppliedVolume - _normalVolume) > 0.01f || _hasSavedRecovery))
                {
                    bool restored = _audioBackend.SetSpotifyVolume(_normalVolume);
                    _lastSetVolumeSucceeded = restored;
                    if (restored)
                    {
                        _currentAppliedVolume = _normalVolume;
                        ClearRecoveryState();
                    }
                }
                _lastTriggerApp = null;
                _phase = DuckerPhase.Idle;
                return;
            }
        }

        // SmoothDuck mode: fade from current volume back to _normalVolume
        StartFade(from: _currentAppliedVolume, to: _normalVolume, durationMs: _settings.FadeInMs);
        _phase = DuckerPhase.FadingIn;
    }

    private bool IsSpotifyCurrentlyPlaying(float spotifyPeak, bool spotifySessionActive)
    {
        // Refresh GSMTC synchronously right before making a pause decision for max accuracy
        var info = _mediaController.GetTrackInfo();
        _cachedTrackInfo = info;
        _trackInfoRefreshAccMs = 0;

        if (info.IsAvailable)
            return info.IsPlaying;

        // Fallback if GSMTC is unavailable: check Spotify's own WASAPI audio meter
        return spotifySessionActive && spotifyPeak > 0.0005f;
    }

    private void PauseSpotifyIfPlaying(float spotifyPeak, bool spotifySessionActive)
    {
        if (IsSpotifyCurrentlyPlaying(spotifyPeak, spotifySessionActive))
        {
            if (_mediaController.TryPause())
            {
                _pausedByDucker = true;
            }
        }
        else
        {
            _pausedByDucker = false;
        }
    }

    private void StartFade(float from, float to, double durationMs)
    {
        _fadeStartVolume = Math.Clamp(from, 0f, 1f);
        _fadeTargetVolume = Math.Clamp(to, 0f, 1f);
        _fadeElapsedMs = 0;
        _fadeDurationMs = Math.Max(1, durationMs);
    }

    private void AdvanceFade(double deltaMs, bool spotifyDetected)
    {
        _fadeElapsedMs += deltaMs;
        double t = Math.Clamp(_fadeElapsedMs / _fadeDurationMs, 0.0, 1.0);
        // Smoothstep easing for natural studio-style volume transition
        double eased = t * t * (3.0 - 2.0 * t);
        float vol = (float)(_fadeStartVolume + (_fadeTargetVolume - _fadeStartVolume) * eased);
        _currentAppliedVolume = Math.Clamp(vol, 0f, 1f);

        if (spotifyDetected)
        {
            if (_phase == DuckerPhase.DuckingOut)
            {
                PersistRecoveryIfLowering(_fadeTargetVolume);
            }
            _lastSetVolumeSucceeded = _audioBackend.SetSpotifyVolume(_currentAppliedVolume);
        }
    }

    private void TryApplyPendingRecovery(ref float spotifyVolume, bool editorPlaying)
    {
        if (_pendingRecovery is null) return;

        var rec = _pendingRecovery;
        bool appearsStuckLow = spotifyVolume <= rec.DuckedVolume + 0.05f && spotifyVolume < rec.NormalVolume - 0.03f;
        if (!appearsStuckLow)
        {
            // User already raised Spotify's volume manually before relaunch
            _normalVolume = spotifyVolume;
            _currentAppliedVolume = spotifyVolume;
            ClearRecoveryState();
            return;
        }

        _normalVolume = rec.NormalVolume;

        if (editorPlaying)
        {
            // Another watched app is already playing at startup: keep Spotify quiet now,
            // but preserve NormalVolume & recovery file so it restores fully when the app stops!
            _currentAppliedVolume = spotifyVolume;
            _pendingRecovery = null;
            _hasSavedRecovery = true;
            _savedRecoveryDuckedVolume = rec.DuckedVolume;
            return;
        }

        bool restored = _audioBackend.SetSpotifyVolume(rec.NormalVolume);
        _lastSetVolumeSucceeded = restored;
        if (restored)
        {
            spotifyVolume = rec.NormalVolume;
            _currentAppliedVolume = rec.NormalVolume;
            ClearRecoveryState();
        }
    }

    private void PersistRecoveryIfLowering(float targetVolume)
    {
        if (_normalVolume <= targetVolume + 0.01f)
            return;

        if (!_hasSavedRecovery || Math.Abs(_savedRecoveryDuckedVolume - targetVolume) > 0.01f)
        {
            _hasSavedRecovery = true;
            _savedRecoveryDuckedVolume = targetVolume;
            _recoveryStore?.Save(new DuckRecoveryState(_normalVolume, targetVolume));
        }
    }

    private void ClearRecoveryState()
    {
        _pendingRecovery = null;
        _hasSavedRecovery = false;
        _savedRecoveryDuckedVolume = -1f;
        _recoveryStore?.Clear();
    }

    private DuckerStateSnapshot BuildSnapshot(
        bool spotifyDetected,
        float spotifyVolume,
        float spotifyPeak,
        float editorPeak,
        string? triggerApp,
        Dictionary<string, AudioSessionInfo> runningByProc)
    {
        double holdRemaining = _phase == DuckerPhase.Holding
            ? Math.Max(0, (_settings.HoldDelayMs - _holdElapsedMs) / 1000.0)
            : 0;

        var runningList = runningByProc.Values
            .OrderByDescending(s => s.PeakLevel > 0.001f)
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var snap = new DuckerStateSnapshot(
            Phase: _phase,
            IsEnabled: _settings.IsEnabled,
            Mode: _settings.Mode,
            SpotifyDetected: spotifyDetected,
            SpotifyCurrentVolume: spotifyVolume,
            SpotifyNormalVolume: _normalVolume,
            SpotifyPeakLevel: spotifyPeak,
            EditorPeakLevel: editorPeak,
            TriggerAppName: triggerApp,
            HoldRemainingSeconds: holdRemaining,
            PausedByDucker: _pausedByDucker,
            TrackInfo: _cachedTrackInfo,
            RunningAudioApps: runningList);

        LatestSnapshot = snap;
        return snap;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAndRestore();
    }
}
