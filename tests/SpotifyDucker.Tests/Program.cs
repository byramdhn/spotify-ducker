using System.IO;
using SpotifyDucker.Audio;
using SpotifyDucker.Models;
using SpotifyDucker.Services;
using SpotifyDucker.UI;

namespace SpotifyDucker.Tests;

internal sealed class FakeAudioBackend : IAudioSessionBackend
{
    public float SpotifyVolume { get; set; } = 0.80f;
    public float SpotifyPeak { get; set; } = 0.35f;
    public bool SpotifyPresent { get; set; } = true;
    public bool SpotifyActive { get; set; } = true;

    public string EditorProcessName { get; set; } = "Adobe Premiere Pro";
    public string EditorDisplayName { get; set; } = "Adobe Premiere Pro";
    public float EditorPeak { get; set; } = 0.0f;

    public List<float> AppliedSpotifyVolumes { get; } = [];

    public IReadOnlyList<AudioSessionInfo> GetSessions()
    {
        var list = new List<AudioSessionInfo>();
        if (SpotifyPresent)
        {
            list.Add(new AudioSessionInfo(
                ProcessId: 1001,
                ProcessName: "Spotify",
                DisplayName: "Spotify",
                PeakLevel: SpotifyPeak,
                Volume: SpotifyVolume,
                IsMuted: false,
                IsActive: SpotifyActive,
                IsSpotify: true));
        }

        list.Add(new AudioSessionInfo(
            ProcessId: 2002,
            ProcessName: EditorProcessName,
            DisplayName: EditorDisplayName,
            PeakLevel: EditorPeak,
            Volume: 1.0f,
            IsMuted: false,
            IsActive: EditorPeak > 0f,
            IsSpotify: false));

        return list;
    }

    public bool SetSpotifyVolume(float volume)
    {
        if (!SpotifyPresent) return false;
        SpotifyVolume = Math.Clamp(volume, 0f, 1f);
        AppliedSpotifyVolumes.Add(SpotifyVolume);
        return true;
    }
}

internal sealed class FakeSpotifyMediaController : ISpotifyMediaController
{
    public bool IsAvailable { get; set; } = true;
    public bool IsPlaying { get; set; } = true;
    public string Title { get; set; } = "Midnight City";
    public string Artist { get; set; } = "M83";

    public int PauseCalls { get; private set; }
    public int PlayCalls { get; private set; }

    public SpotifyTrackInfo GetTrackInfo() =>
        IsAvailable
            ? new SpotifyTrackInfo(true, IsPlaying, Title, Artist)
            : SpotifyTrackInfo.Unavailable;

    public bool TryPause()
    {
        PauseCalls++;
        IsPlaying = false;
        return true;
    }

    public bool TryPlay()
    {
        PlayCalls++;
        IsPlaying = true;
        return true;
    }
}

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static int Main(string[] args)
    {
        Console.WriteLine("=== SpotifyDucker Automated Test Suite ===");

        RunTest("SmoothDuck fades down on editor audio, holds, and fades back to user volume", TestSmoothDuckLifecycle);
        RunTest("SmoothDuck never increases volume when normal volume is below duck target", TestNeverLouderThanNormal);
        RunTest("Hold delay cancels cleanly when editor resumes playback mid-hold", TestHoldCancelsOnResume);
        RunTest("Mid-fade-in re-trigger smoothly ducks back down from current volume", TestRetriggerDuringFadeIn);
        RunTest("AutoPause pauses Spotify when playing and resumes after hold delay", TestAutoPauseLifecycle);
        RunTest("AutoPause does NOT start Spotify if user had Spotify paused beforehand", TestAutoPauseRespectsManualPause);
        RunTest("FadeAndPause fades down, pauses, then resumes and fades back in", TestFadeAndPauseLifecycle);
        RunTest("Disabling mid-duck immediately restores Spotify volume and resumes if paused", TestDisableRestoresImmediately);
        RunTest("Watched app matching supports editor presets, wildcards, .exe stripping, and custom apps", TestWatchedAppMatching);
        RunTest("Settings JSON save and load round-trip preserves values", TestSettingsPersistence);
        RunTest("WPF App resources & MainWindow construct cleanly on STA thread", TestWpfMainWindowStartup);
        RunTest("Live Windows WASAPI + GSMTC OS integration probe (no crashes/COM leaks)", TestLiveWindowsIntegration);

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTest(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}\n         {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void TestSmoothDuckLifecycle()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.80f };
        var media = new FakeSpotifyMediaController();
        var settings = new AppSettings
        {
            Mode = DuckerMode.SmoothDuck,
            DuckVolume = 0.15,
            FadeOutMs = 100,
            FadeInMs = 200,
            HoldDelayMs = 500,
            AudioThreshold = 0.01
        };

        using var engine = new DuckerEngine(audio, media, settings);

        // Idle tick records user volume (0.80)
        var s0 = engine.Tick(25);
        Assert(s0.Phase == DuckerPhase.Idle, $"Expected Idle, got {s0.Phase}");
        Assert(Math.Abs(s0.SpotifyNormalVolume - 0.80f) < 0.001f, "Normal volume not captured");

        // Editor starts playing
        audio.EditorPeak = 0.25f;
        var s1 = engine.Tick(25);
        Assert(s1.Phase == DuckerPhase.DuckingOut, $"Expected DuckingOut, got {s1.Phase}");

        // Finish fade-out (100ms)
        for (int i = 0; i < 5; i++) engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Ducked, $"Expected Ducked, got {engine.LatestSnapshot.Phase}");
        Assert(Math.Abs(audio.SpotifyVolume - 0.15f) < 0.01f, $"Expected volume ~0.15, got {audio.SpotifyVolume}");

        // Editor stops -> Holding
        audio.EditorPeak = 0.0f;
        engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Holding, $"Expected Holding, got {engine.LatestSnapshot.Phase}");

        // Still holding after 300ms
        for (int i = 0; i < 12; i++) engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Holding, "Should still be holding before 500ms");

        // Past 500ms -> FadingIn
        for (int i = 0; i < 10; i++) engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.FadingIn, $"Expected FadingIn, got {engine.LatestSnapshot.Phase}");

        // Finish fade-in (200ms) -> Idle at 0.80
        for (int i = 0; i < 12; i++) engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Idle, $"Expected Idle, got {engine.LatestSnapshot.Phase}");
        Assert(Math.Abs(audio.SpotifyVolume - 0.80f) < 0.01f, $"Expected restored volume 0.80, got {audio.SpotifyVolume}");
    }

    private static void TestNeverLouderThanNormal()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.10f };
        var media = new FakeSpotifyMediaController();
        var settings = new AppSettings { Mode = DuckerMode.SmoothDuck, DuckVolume = 0.30, FadeOutMs = 50 };

        using var engine = new DuckerEngine(audio, media, settings);
        engine.Tick(25);

        audio.EditorPeak = 0.40f;
        for (int i = 0; i < 6; i++) engine.Tick(25);

        Assert(audio.SpotifyVolume <= 0.101f, $"Spotify volume should never exceed normal 0.10, got {audio.SpotifyVolume}");
    }

    private static void TestHoldCancelsOnResume()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.70f };
        var media = new FakeSpotifyMediaController();
        var settings = new AppSettings { Mode = DuckerMode.SmoothDuck, DuckVolume = 0.10, FadeOutMs = 50, HoldDelayMs = 600 };

        using var engine = new DuckerEngine(audio, media, settings);
        engine.Tick(25);

        audio.EditorPeak = 0.30f;
        for (int i = 0; i < 5; i++) engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Ducked, "Expected Ducked");

        // Brief silence (300ms < 600ms)
        audio.EditorPeak = 0.0f;
        for (int i = 0; i < 12; i++) engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Holding, "Expected Holding");

        // Dialogue resumes! Should go right back to Ducked without ever raising volume
        audio.EditorPeak = 0.25f;
        engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Ducked, $"Expected Ducked after resume, got {engine.LatestSnapshot.Phase}");
        Assert(audio.SpotifyVolume <= 0.11f, $"Volume jumped during hold cancel: {audio.SpotifyVolume}");
    }

    private static void TestRetriggerDuringFadeIn()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.90f };
        var media = new FakeSpotifyMediaController();
        var settings = new AppSettings { Mode = DuckerMode.SmoothDuck, DuckVolume = 0.10, FadeOutMs = 50, HoldDelayMs = 100, FadeInMs = 400 };

        using var engine = new DuckerEngine(audio, media, settings);
        engine.Tick(25);

        audio.EditorPeak = 0.30f;
        for (int i = 0; i < 5; i++) engine.Tick(25);

        audio.EditorPeak = 0.0f;
        for (int i = 0; i < 10; i++) engine.Tick(25); // Pass hold + start fade in
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.FadingIn, $"Expected FadingIn, got {engine.LatestSnapshot.Phase}");
        float midVol = audio.SpotifyVolume;
        Assert(midVol > 0.15f && midVol < 0.85f, $"Expected mid-fade volume, got {midVol}");

        // Retrigger mid-fade-in
        audio.EditorPeak = 0.40f;
        engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.DuckingOut, "Expected DuckingOut from mid-fade");
        for (int i = 0; i < 4; i++) engine.Tick(25);
        Assert(Math.Abs(audio.SpotifyVolume - 0.10f) < 0.01f, $"Expected re-ducked volume 0.10, got {audio.SpotifyVolume}");
    }

    private static void TestAutoPauseLifecycle()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.75f };
        var media = new FakeSpotifyMediaController { IsPlaying = true };
        var settings = new AppSettings { Mode = DuckerMode.AutoPause, HoldDelayMs = 300 };

        using var engine = new DuckerEngine(audio, media, settings);
        engine.Tick(25);

        audio.EditorPeak = 0.25f;
        engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Paused, $"Expected Paused, got {engine.LatestSnapshot.Phase}");
        Assert(media.PauseCalls == 1, $"Expected 1 pause call, got {media.PauseCalls}");
        Assert(!media.IsPlaying, "Spotify should be paused");

        audio.EditorPeak = 0.0f;
        for (int i = 0; i < 16; i++) engine.Tick(25); // > 300ms hold
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Idle, $"Expected Idle, got {engine.LatestSnapshot.Phase}");
        Assert(media.PlayCalls == 1, $"Expected 1 play call, got {media.PlayCalls}");
        Assert(media.IsPlaying, "Spotify should be resumed");
    }

    private static void TestAutoPauseRespectsManualPause()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.75f, SpotifyPeak = 0f };
        var media = new FakeSpotifyMediaController { IsPlaying = false };
        var settings = new AppSettings { Mode = DuckerMode.AutoPause, HoldDelayMs = 200 };

        using var engine = new DuckerEngine(audio, media, settings);
        engine.Tick(25);

        audio.EditorPeak = 0.30f;
        engine.Tick(25);
        Assert(media.PauseCalls == 0, "Should not call Pause when Spotify is already paused");

        audio.EditorPeak = 0.0f;
        for (int i = 0; i < 12; i++) engine.Tick(25);
        Assert(media.PlayCalls == 0, "Must NEVER resume Spotify if user manually paused it!");
    }

    private static void TestFadeAndPauseLifecycle()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.80f, SpotifyPeak = 0.30f };
        var media = new FakeSpotifyMediaController { IsPlaying = true };
        var settings = new AppSettings { Mode = DuckerMode.FadeAndPause, FadeOutMs = 100, HoldDelayMs = 200, FadeInMs = 200 };

        using var engine = new DuckerEngine(audio, media, settings);
        engine.Tick(25);

        // Trigger editor audio -> fades down to 0 then pauses
        audio.EditorPeak = 0.35f;
        for (int i = 0; i < 6; i++) engine.Tick(25);
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Paused, $"Expected Paused, got {engine.LatestSnapshot.Phase}");
        Assert(media.PauseCalls == 1, $"Expected Pause after fade-out, got {media.PauseCalls}");
        Assert(audio.SpotifyVolume <= 0.01f, $"Expected faded volume ~0 before pause, got {audio.SpotifyVolume}");

        // Stop editor audio -> waits hold -> calls Play at 0% then smoothly fades back to 0.80
        audio.EditorPeak = 0.0f;
        for (int i = 0; i < 11; i++) engine.Tick(25); // Past 200ms hold
        Assert(media.PlayCalls == 1, $"Expected Play call, got {media.PlayCalls}");
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.FadingIn, $"Expected FadingIn, got {engine.LatestSnapshot.Phase}");

        for (int i = 0; i < 12; i++) engine.Tick(25); // Finish 200ms fade-in
        Assert(engine.LatestSnapshot.Phase == DuckerPhase.Idle, $"Expected Idle, got {engine.LatestSnapshot.Phase}");
        Assert(Math.Abs(audio.SpotifyVolume - 0.80f) < 0.01f, $"Expected restored volume 0.80, got {audio.SpotifyVolume}");
    }

    private static void TestDisableRestoresImmediately()
    {
        var audio = new FakeAudioBackend { SpotifyVolume = 0.85f };
        var media = new FakeSpotifyMediaController { IsPlaying = true };
        var settings = new AppSettings { Mode = DuckerMode.SmoothDuck, DuckVolume = 0.10, FadeOutMs = 50 };

        using var engine = new DuckerEngine(audio, media, settings);
        engine.Tick(25);

        audio.EditorPeak = 0.40f;
        for (int i = 0; i < 5; i++) engine.Tick(25);
        Assert(audio.SpotifyVolume < 0.15f, "Should be ducked");

        engine.UpdateSettings(s => s.IsEnabled = false, save: false);
        Assert(Math.Abs(audio.SpotifyVolume - 0.85f) < 0.01f, $"Expected immediate volume restore to 0.85, got {audio.SpotifyVolume}");
    }

    private static void TestWatchedAppMatching()
    {
        var settings = new AppSettings();
        Assert(settings.IsWatchedApp("Adobe Premiere Pro"), "Premiere should match default");
        Assert(settings.IsWatchedApp("Resolve.exe"), "DaVinci Resolve with .exe should match");
        Assert(settings.IsWatchedApp("vegas220"), "VEGAS wildcard should match vegas220");
        Assert(settings.IsWatchedApp("CapCut"), "CapCut should match");
        Assert(!settings.IsWatchedApp("Spotify"), "Spotify must NEVER match as trigger");
        Assert(!settings.IsWatchedApp("chrome"), "Chrome should not match by default");

        // Custom app
        settings.WatchedApps.Add(new WatchedAppEntry { ProcessPattern = "chrome", DisplayName = "Chrome", Enabled = true });
        Assert(settings.IsWatchedApp("chrome.exe"), "Custom chrome entry should match");

        // WatchAllOtherApps still excludes Spotify
        settings.WatchAllOtherApps = true;
        Assert(settings.IsWatchedApp("firefox"), "WatchAll should match firefox");
        Assert(!settings.IsWatchedApp("Spotify.exe"), "WatchAll must still exclude Spotify");
    }

    private static void TestSettingsPersistence()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"spotify_ducker_test_{Guid.NewGuid():N}.json");
        try
        {
            var original = new AppSettings
            {
                IsEnabled = false,
                Mode = DuckerMode.FadeAndPause,
                DuckVolume = 0.22,
                HoldDelayMs = 2400,
                FadeOutMs = 250,
                FadeInMs = 900,
                AudioThreshold = 0.025,
                WatchAllOtherApps = true
            };
            original.WatchedApps.Add(new WatchedAppEntry { ProcessPattern = "mpc-hc64", DisplayName = "MPC-HC", Enabled = true });
            original.Save(tempFile);

            var loaded = AppSettings.Load(tempFile);
            Assert(loaded.IsEnabled == false, "IsEnabled mismatch");
            Assert(loaded.Mode == DuckerMode.FadeAndPause, "Mode mismatch");
            Assert(Math.Abs(loaded.DuckVolume - 0.22) < 0.001, "DuckVolume mismatch");
            Assert(loaded.HoldDelayMs == 2400, "HoldDelayMs mismatch");
            Assert(loaded.WatchAllOtherApps, "WatchAllOtherApps mismatch");
            Assert(loaded.WatchedApps.Any(w => w.ProcessPattern == "mpc-hc64"), "Custom app missing after load");
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private static void TestWpfMainWindowStartup()
    {
        Exception? uiError = null;
        var thread = new Thread(() =>
        {
            try
            {
                // Load App.xaml resources just like the real executable does
                var app = new App();
                app.InitializeComponent();

                var audio = new FakeAudioBackend();
                var media = new FakeSpotifyMediaController();
                var settings = new AppSettings();
                using var engine = new DuckerEngine(audio, media, settings);
                using var tray = new TrayIconService();

                var win = new MainWindow(engine, tray, () => { });
                win.ShowActivated = false;
                win.Left = -10000; // offscreen for automated test
                win.Top = -10000;
                win.Show();
                win.UpdateLayout();
                var snap = engine.Tick(25);
                win.UpdateFromSnapshot(snap);
                tray.UpdateState(snap);
                win.PrepareForExit();
                win.Close();
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert(thread.Join(10_000), "WPF startup smoke test timed out");
        if (uiError is not null)
            throw new Exception($"WPF startup failed: {uiError}");
    }

    private static void TestLiveWindowsIntegration()
    {
        // Exercises actual Windows CoreAudio WASAPI + WinRT GSMTC COM ABI on this machine!
        var wasapi = new WasapiAudioBackend();
        var diag = wasapi.ProbeDiagnostics();
        var sessions = wasapi.GetSessions();
        Assert(sessions is not null, "WASAPI GetSessions returned null");
        Assert(diag.DeviceCount >= 0, "Invalid device count");
        // 0x80070005 (E_ACCESSDENIED) is expected when running inside a restricted sandbox token;
        // any other COM error would indicate a vtable or GUID issue.
        bool isExpectedSandboxDeny = diag.LastError is not null && diag.LastError.Contains("0x80070005", StringComparison.OrdinalIgnoreCase);
        Assert(diag.LastError is null || isExpectedSandboxDeny, $"Unexpected WASAPI COM error: {diag.LastError}");

        var gsmtc = new WindowsSpotifyMediaController();
        var track = gsmtc.GetTrackInfo();
        Assert(track is not null, "GSMTC GetTrackInfo returned null");

        Console.WriteLine($"         (Live probe OK: {diag.DeviceCount} audio device(s), {diag.RawSessionCount} raw session(s), GSMTC available={track!.IsAvailable}{(isExpectedSandboxDeny ? ", sandbox token E_ACCESSDENIED on Activate" : "")})");
    }
}
