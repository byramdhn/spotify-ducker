using System.Windows;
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
    private DuckerEngine? _engine;
    private TrayIconService? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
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
        _engine = new DuckerEngine(audioBackend, mediaController, settings);

        _trayIcon = new TrayIconService();
        _trayIcon.OpenRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _trayIcon.ToggleEnabledRequested += () => Dispatcher.BeginInvoke(ToggleDuckerEnabled);
        _trayIcon.ModeChangeRequested += mode => Dispatcher.BeginInvoke(() => ChangeMode(mode));
        _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

        _mainWindow = new MainWindow(_engine, _trayIcon, ExitApplication);
        MainWindow = _mainWindow;

        _engine.StateUpdated += snapshot =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _trayIcon?.UpdateState(snapshot);
                _mainWindow?.UpdateFromSnapshot(snapshot);
            });
        };

        SystemEvents.SessionEnding += OnSessionEnding;

        _engine.Start();

        bool startMinimized = settings.StartMinimized || e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowMainWindow();
        }
        else
        {
            // Ensure HWND is created so global hotkey registers even when started minimized
            _mainWindow.EnsureInitializedForHotkey();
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
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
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
