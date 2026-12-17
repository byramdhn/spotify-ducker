using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SpotifyDucker.Audio;
using SpotifyDucker.Models;
using SpotifyDucker.Services;
using SpotifyDucker.UI;

namespace SpotifyDucker;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\SpotifyDucker_SingleInstance_Mutex";
    private Mutex? _singleInstanceMutex;
    private WatchdogService? _watchdog;
    private DuckerEngine? _engine;
    private TrayIconService? _trayIcon;
    private MainWindow? _mainWindow;
    private int _uiUpdatePending;
    private long _lastUiDispatchTick;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Use software rendering (0 MB GPU VRAM / zero Direct3D9 GPU contexts)
        // so we NEVER conflict with Premiere Pro, DaVinci Resolve, After Effects, or CapCut!
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        try
        {
            base.OnStartup(e);

            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                System.Windows.MessageBox.Show(
                    "Spotify Ducker is already running in your system tray.",
                    "Spotify Ducker",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Shutdown();
                return;
            }

            var settings = AppSettings.Load();
            var audioBackend = new WasapiAudioBackend();
            var mediaController = new WindowsSpotifyMediaController();
            var recoveryStore = new FileDuckRecoveryStore();
            _engine = new DuckerEngine(audioBackend, mediaController, settings, recoveryStore);

            _trayIcon = new TrayIconService();
            _trayIcon.OpenRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
            _trayIcon.ToggleEnabledRequested += () => Dispatcher.BeginInvoke(ToggleDuckerEnabled);
            _trayIcon.ModeChangeRequested += mode => Dispatcher.BeginInvoke(() => ChangeMode(mode));
            _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

            _mainWindow = new MainWindow(_engine, _trayIcon, ExitApplication);
            MainWindow = _mainWindow;

            _engine.StateUpdated += OnEngineStateUpdated;

            SystemEvents.SessionEnding += OnSessionEnding;

            _watchdog = WatchdogService.StartForCurrentProcess();

            _engine.Start();

            bool startMinimized = settings.StartMinimized || e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            if (!startMinimized)
            {
                ShowMainWindow();
            }
            else
            {
                _mainWindow.EnsureInitializedForHotkey();
            }
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            System.Windows.MessageBox.Show(
                $"Spotify Ducker encountered an error while starting:\n\n{ex.Message}\n\nDetails saved to %AppData%\\SpotifyDucker\\crash.log",
                "Spotify Ducker Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            ExitApplication();
        }
    }

    private void OnEngineStateUpdated(DuckerStateSnapshot snapshot)
    {
        if (_isExiting) return;

        // Throttle UI refreshes (~16 FPS) and never pile up queued Dispatcher frames
        long now = Environment.TickCount64;
        if (now - _lastUiDispatchTick < 60)
            return;

        if (Interlocked.CompareExchange(ref _uiUpdatePending, 1, 0) != 0)
            return;

        _lastUiDispatchTick = now;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            try
            {
                if (_isExiting) return;
                var latest = _engine?.LatestSnapshot ?? snapshot;
                _trayIcon?.UpdateState(latest);
                _mainWindow?.UpdateFromSnapshot(latest);
            }
            finally
            {
                Interlocked.Exchange(ref _uiUpdatePending, 0);
            }
        }));
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);
        System.Windows.MessageBox.Show(
            $"Spotify Ducker encountered an error:\n\n{e.Exception.Message}\n\nDetails saved to %AppData%\\SpotifyDucker\\crash.log",
            "Spotify Ducker Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        ExitApplication();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogCrash(ex);
        }
        CleanupAndRestore();
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.SettingsDirectory);
            string logPath = Path.Combine(AppSettings.SettingsDirectory, "crash.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch
        {
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Activate();
        _mainWindow.Focus();
    }

    private void ToggleDuckerEnabled()
    {
        if (_engine is null) return;
        _engine.UpdateSettings(s => s.IsEnabled = !s.IsEnabled);
        _mainWindow?.SyncControlsFromSettings();
    }

    private void ChangeMode(DuckerMode mode)
    {
        if (_engine is null) return;
        _engine.UpdateSettings(s => s.Mode = mode);
        _mainWindow?.SyncControlsFromSettings();
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        CleanupAndRestore();
    }

    private void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;
        CleanupAndRestore();
        Shutdown();
    }

    private void CleanupAndRestore()
    {
        try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { }
        try { _mainWindow?.PrepareForExit(); } catch { }
        try { _engine?.Dispose(); } catch { }
        try { _watchdog?.Dispose(); } catch { }
        try { _trayIcon?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupAndRestore();
        base.OnExit(e);
    }
}
