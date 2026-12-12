using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using SpotifyDucker.Audio;
using SpotifyDucker.Models;
using SpotifyDucker.Services;

namespace SpotifyDucker.UI;

public partial class MainWindow : Window
{
    private readonly DuckerEngine _engine;
    private readonly TrayIconService _trayIcon;
    private readonly Action _exitAction;
    private readonly GlobalHotkeyService _hotkeyService = new();

    private bool _isSyncingUi;
    private bool _allowRealClose;
    private bool _hasShownTrayHint;
    private string _lastRunningAppsSignature = string.Empty;

    private static readonly SolidColorBrush BrushGreen = new(Color.FromRgb(29, 185, 84));
    private static readonly SolidColorBrush BrushGreenSoft = new(Color.FromArgb(34, 29, 185, 84));
    private static readonly SolidColorBrush BrushAmber = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush BrushAmberSoft = new(Color.FromArgb(38, 245, 158, 11));
    private static readonly SolidColorBrush BrushMuted = new(Color.FromRgb(107, 114, 128));
    private static readonly SolidColorBrush BrushSurface = new(Color.FromRgb(33, 35, 46));
    private static readonly SolidColorBrush BrushBorderSubtle = new(Color.FromRgb(42, 44, 56));
    private static readonly SolidColorBrush BrushTextPrimary = new(Color.FromRgb(244, 244, 246));
    private static readonly SolidColorBrush BrushTextSecondary = new(Color.FromRgb(156, 163, 175));

    public MainWindow(DuckerEngine engine, TrayIconService trayIcon, Action exitAction)
    {
        _engine = engine;
        _trayIcon = trayIcon;
        _exitAction = exitAction;
        _isSyncingUi = true;

        InitializeComponent();

        CustomAppInput.TextChanged += (_, _) =>
        {
            CustomAppPlaceholder.Visibility = string.IsNullOrEmpty(CustomAppInput.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        };

        SourceInitialized += OnSourceInitialized;
        SyncControlsFromSettings();
    }

    public void EnsureInitializedForHotkey()
    {
        var helper = new WindowInteropHelper(this);
        IntPtr hwnd = helper.EnsureHandle();
        AttachHotkey(hwnd);
    }

    public void PrepareForExit()
    {
        _allowRealClose = true;
        _hotkeyService.Dispose();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        AttachHotkey(hwnd);
    }

    private void AttachHotkey(IntPtr hwnd)
    {
        _hotkeyService.HotkeyPressed -= OnGlobalHotkeyPressed;
        _hotkeyService.HotkeyPressed += OnGlobalHotkeyPressed;
        _hotkeyService.Attach(hwnd, _engine.Settings.EnableGlobalHotkey);
    }

    private void OnGlobalHotkeyPressed()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _engine.UpdateSettings(s => s.IsEnabled = !s.IsEnabled);
            SyncControlsFromSettings();
            string state = _engine.Settings.IsEnabled ? "Enabled" : "Disabled (Spotify restored)";
            _trayIcon.ShowBalloon("Spotify Ducker", $"Ducker {state}");
        });
    }

    public void SyncControlsFromSettings()
    {
        _isSyncingUi = true;
        try
        {
            var s = _engine.Settings;
            MasterEnableToggle.IsChecked = s.IsEnabled;
            PowerStateLabel.Text = s.IsEnabled ? "ACTIVE" : "OFF";
            PowerStateLabel.Foreground = s.IsEnabled ? BrushGreen : BrushMuted;

            DuckVolumeSlider.Value = Math.Round(s.DuckVolume * 100);
            DuckVolValueText.Text = $"{Math.Round(s.DuckVolume * 100):0}%";

            HoldDelaySlider.Value = s.HoldDelayMs;
            HoldDelayValueText.Text = $"{s.HoldDelayMs / 1000.0:0.0} s";

            FadeOutSlider.Value = s.FadeOutMs;
            FadeOutValueText.Text = $"{s.FadeOutMs} ms";

            FadeInSlider.Value = s.FadeInMs;
            FadeInValueText.Text = $"{s.FadeInMs} ms";

            double thresholdPct = Math.Round(s.AudioThreshold * 100.0, 1);
            ThresholdSlider.Value = Math.Clamp(thresholdPct, ThresholdSlider.Minimum, ThresholdSlider.Maximum);
            ThresholdValueText.Text = $"{thresholdPct:0.0}%";

            WatchAllToggle.IsChecked = s.WatchAllOtherApps;
            MinimizeToTrayCheck.IsChecked = s.MinimizeToTrayOnClose;
            StartWithWindowsCheck.IsChecked = StartupService.IsStartupEnabled();

            UpdateModeCardsVisual(s.Mode);
            UpdateThresholdMarkerPosition();
            RebuildWatchedAppsList();
        }
        finally
        {
            _isSyncingUi = false;
        }
    }

    private void UpdateModeCardsVisual(DuckerMode mode)
    {
        SetModeCardSelected(ModeSmoothDuckCard, mode == DuckerMode.SmoothDuck);
        SetModeCardSelected(ModeAutoPauseCard, mode == DuckerMode.AutoPause);
        SetModeCardSelected(ModeFadePauseCard, mode == DuckerMode.FadeAndPause);

        DuckVolumePanel.Opacity = mode == DuckerMode.SmoothDuck ? 1.0 : 0.4;
        DuckVolumePanel.IsEnabled = mode == DuckerMode.SmoothDuck;

        FadeSpeedsPanel.Opacity = mode == DuckerMode.AutoPause ? 0.4 : 1.0;
        FadeSpeedsPanel.IsEnabled = mode != DuckerMode.AutoPause;
    }

    private static void SetModeCardSelected(Border card, bool selected)
    {
        card.Background = selected ? BrushGreenSoft : BrushSurface;
        card.BorderBrush = selected ? BrushGreen : BrushBorderSubtle;
        card.BorderThickness = selected ? new Thickness(1.5) : new Thickness(1);
    }

    public void UpdateFromSnapshot(DuckerStateSnapshot snap)
    {
        // Status banner
        bool isActing = snap.Phase is DuckerPhase.DuckingOut or DuckerPhase.Ducked or DuckerPhase.Paused or DuckerPhase.Holding or DuckerPhase.FadingIn;

        if (!snap.IsEnabled)
        {
            StatusDot.Fill = BrushMuted;
            StatusCard.BorderBrush = BrushBorderSubtle;
            StatusTitleText.Text = "Ducker Paused — Off";
        }
        else if (snap.Phase is DuckerPhase.DuckingOut or DuckerPhase.Ducked)
        {
            StatusDot.Fill = BrushAmber;
            StatusCard.BorderBrush = BrushAmber;
            StatusTitleText.Text = $"Ducking for {snap.TriggerAppName ?? "Editor"}";
        }
        else if (snap.Phase == DuckerPhase.Paused)
        {
            StatusDot.Fill = BrushAmber;
            StatusCard.BorderBrush = BrushAmber;
            StatusTitleText.Text = snap.PausedByDucker
                ? $"Spotify Paused — {snap.TriggerAppName ?? "Editor"}"
                : $"Editor Playing — {snap.TriggerAppName ?? "Editor"}";
        }
        else if (snap.Phase == DuckerPhase.Holding)
        {
            StatusDot.Fill = BrushAmber;
            StatusCard.BorderBrush = BrushAmber;
            StatusTitleText.Text = $"Holding — Restoring in {snap.HoldRemainingSeconds:0.0}s";
        }
        else if (snap.Phase == DuckerPhase.FadingIn)
        {
            StatusDot.Fill = BrushGreen;
            StatusCard.BorderBrush = BrushGreen;
            StatusTitleText.Text = "Fading Spotify back up...";
        }
        else if (!snap.SpotifyDetected)
        {
            StatusDot.Fill = BrushMuted;
            StatusCard.BorderBrush = BrushBorderSubtle;
            StatusTitleText.Text = "Listening — Waiting for Spotify";
        }
        else
        {
            StatusDot.Fill = BrushGreen;
            StatusCard.BorderBrush = BrushBorderSubtle;
            StatusTitleText.Text = "Listening — Ready";
        }

        // Now playing line
        if (snap.TrackInfo.IsAvailable && !string.IsNullOrWhiteSpace(snap.TrackInfo.FormattedTrack))
        {
            string playGlyph = snap.TrackInfo.IsPlaying ? "▶" : "❚❚";
            TrackInfoText.Text = $"{playGlyph}  {snap.TrackInfo.FormattedTrack}";
        }
        else if (snap.SpotifyDetected)
        {
            TrackInfoText.Text = snap.SpotifyPeakLevel > 0.001f ? "▶  Spotify playing" : "Spotify connected";
        }
        else
        {
            TrackInfoText.Text = "Start playing music on Spotify Desktop";
        }

        // Meters (only update visual widths if window is visible)
        if (IsVisible)
        {
            double editorWidth = EditorMeterContainer.ActualWidth;
            if (editorWidth > 0)
            {
                double scaledPeak = ScalePeakForMeter(snap.EditorPeakLevel);
                EditorMeterFill.Width = Math.Clamp(scaledPeak * editorWidth, 0, editorWidth);
                EditorMeterFill.Background = snap.EditorPeakLevel >= _engine.Settings.AudioThreshold
                    ? BrushAmber
                    : BrushGreen;
            }

            EditorPeakText.Text = $"{snap.EditorPeakLevel * 100.0:0.0}%";

            double spotWidth = SpotifyMeterContainer.ActualWidth;
            if (spotWidth > 0)
            {
                double volRatio = snap.SpotifyDetected ? Math.Clamp(snap.SpotifyCurrentVolume, 0, 1) : 0;
                SpotifyMeterFill.Width = volRatio * spotWidth;
                SpotifyMeterFill.Background = isActing ? BrushAmber : BrushGreen;
            }

            if (snap.SpotifyDetected)
            {
                int curPct = (int)Math.Round(snap.SpotifyCurrentVolume * 100);
                int normPct = (int)Math.Round(snap.SpotifyNormalVolume * 100);
                SpotifyVolText.Text = isActing && curPct != normPct
                    ? $"{curPct}% (normal {normPct}%)"
                    : $"{curPct}%";
            }
            else
            {
                SpotifyVolText.Text = "Not detected";
            }

            UpdateRunningAppsPanel(snap.RunningAudioApps);
        }
    }

    // Visual perceptual curve so low audio levels (0.5%-15%) are easy to see on the meter
    private static double ScalePeakForMeter(double linearPeak)
    {
        double clamped = Math.Clamp(linearPeak, 0.0, 1.0);
        return Math.Pow(clamped, 0.5);
    }

    private void UpdateThresholdMarkerPosition()
    {
        if (_engine is null || EditorMeterContainer is null || ThresholdMarker is null) return;
        double width = EditorMeterContainer.ActualWidth;
        if (width <= 0) return;
        double scaledThreshold = ScalePeakForMeter(_engine.Settings.AudioThreshold);
        double x = Math.Clamp(scaledThreshold * width, 0, Math.Max(0, width - 2));
        ThresholdMarker.Margin = new Thickness(x, -2, 0, -2);
    }

    private void EditorMeterContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateThresholdMarkerPosition();
    }

    private void UpdateRunningAppsPanel(IReadOnlyList<AudioSessionInfo> runningApps)
    {
        var settings = _engine.Settings;
        var sigParts = new List<string>(runningApps.Count);
        foreach (var app in runningApps)
        {
            bool active = app.PeakLevel >= settings.AudioThreshold;
            bool watched = settings.IsWatchedApp(app.ProcessName, app.DisplayName);
            sigParts.Add($"{app.ProcessName}|{(active ? 1 : 0)}|{(watched ? 1 : 0)}");
        }
        string sig = string.Join(";", sigParts);
        if (sig == _lastRunningAppsSignature)
            return;
        _lastRunningAppsSignature = sig;

        RunningAppsPanel.Children.Clear();

        if (runningApps.Count == 0)
        {
            RunningAppsPanel.Children.Add(new TextBlock
            {
                Text = "No other audio apps detected yet — play a video to see it here",
                FontSize = 11.5,
                Foreground = BrushMuted,
                Margin = new Thickness(6, 8, 6, 8),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var app in runningApps)
        {
            bool isAudioActive = app.PeakLevel >= settings.AudioThreshold;
            bool isWatchedExplicit = settings.WatchedApps.Any(w => w.Enabled && AppSettings.PatternMatches(w.ProcessPattern, app.ProcessName));

            var row = new Grid { Margin = new Thickness(4, 3, 4, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = isAudioActive ? BrushAmber : BrushMuted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 8, 0)
            };
            Grid.SetColumn(dot, 0);

            var labelStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labelStack.Children.Add(new TextBlock
            {
                Text = app.DisplayName,
                FontSize = 12,
                Foreground = BrushTextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (!string.Equals(app.DisplayName, app.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                labelStack.Children.Add(new TextBlock
                {
                    Text = app.ProcessName + ".exe",
                    FontSize = 10,
                    Foreground = BrushMuted
                });
            }
            Grid.SetColumn(labelStack, 1);

            var btn = new System.Windows.Controls.Button
            {
                Content = isWatchedExplicit ? "Watching ✓" : "+ Watch",
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11,
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = isWatchedExplicit ? BrushGreenSoft : BrushSurface,
                Foreground = isWatchedExplicit ? BrushGreen : BrushTextPrimary,
                BorderBrush = isWatchedExplicit ? BrushGreen : BrushBorderSubtle,
                BorderThickness = new Thickness(1),
                Style = (Style)FindResource("SubtleButtonStyle")
            };
            string procCopy = app.ProcessName;
            string dispCopy = app.DisplayName;
            btn.Click += (_, _) => ToggleRunningAppWatch(procCopy, dispCopy);
            Grid.SetColumn(btn, 2);

            row.Children.Add(dot);
            row.Children.Add(labelStack);
            row.Children.Add(btn);
            RunningAppsPanel.Children.Add(row);
        }
    }

    private void ToggleRunningAppWatch(string processName, string displayName)
    {
        _engine.UpdateSettings(s =>
        {
            var existing = s.WatchedApps.FirstOrDefault(w => AppSettings.PatternMatches(w.ProcessPattern, processName));
            if (existing is not null)
            {
                existing.Enabled = !existing.Enabled;
            }
            else
            {
                s.WatchedApps.Insert(0, new WatchedAppEntry
                {
                    ProcessPattern = AppSettings.NormalizeProcessName(processName),
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? processName : displayName,
                    Enabled = true,
                    IsDefaultPreset = false
                });
            }
        });

        _lastRunningAppsSignature = string.Empty;
        RebuildWatchedAppsList();
    }

    private void RebuildWatchedAppsList()
    {
        WatchedAppsPanel.Children.Clear();
        var apps = _engine.Settings.WatchedApps;
        int enabledCount = apps.Count(a => a.Enabled);
        WatchedCountText.Text = _engine.Settings.WatchAllOtherApps
            ? "All apps active"
            : $"{enabledCount} active";

        WatchedAppsPanel.Opacity = _engine.Settings.WatchAllOtherApps ? 0.5 : 1.0;

        foreach (var entry in apps)
        {
            var row = new Grid { Margin = new Thickness(4, 3, 4, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cb = new System.Windows.Controls.CheckBox
            {
                IsChecked = entry.Enabled,
                Style = (Style)FindResource("DarkCheckBoxStyle"),
                VerticalAlignment = VerticalAlignment.Center
            };

            var contentStack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            contentStack.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 12,
                Foreground = BrushTextPrimary
            });
            contentStack.Children.Add(new TextBlock
            {
                Text = $" ({entry.ProcessPattern})",
                FontSize = 10.5,
                Foreground = BrushMuted,
                VerticalAlignment = VerticalAlignment.Center
            });
            cb.Content = contentStack;

            var entryCopy = entry;
            cb.Checked += (_, _) =>
            {
                _engine.UpdateSettings(_ => entryCopy.Enabled = true);
                _lastRunningAppsSignature = string.Empty;
                UpdateWatchedCountLabel();
            };
            cb.Unchecked += (_, _) =>
            {
                _engine.UpdateSettings(_ => entryCopy.Enabled = false);
                _lastRunningAppsSignature = string.Empty;
                UpdateWatchedCountLabel();
            };
            Grid.SetColumn(cb, 0);
            row.Children.Add(cb);

            if (!entry.IsDefaultPreset)
            {
                var delBtn = new System.Windows.Controls.Button
                {
                    Content = "×",
                    FontSize = 13,
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    Background = Brushes.Transparent,
                    Foreground = BrushMuted,
                    BorderThickness = new Thickness(0),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "Remove custom app"
                };
                delBtn.Click += (_, _) =>
                {
                    _engine.UpdateSettings(s => s.WatchedApps.Remove(entryCopy));
                    _lastRunningAppsSignature = string.Empty;
                    RebuildWatchedAppsList();
                };
                Grid.SetColumn(delBtn, 1);
                row.Children.Add(delBtn);
            }

            WatchedAppsPanel.Children.Add(row);
        }
    }

    private void UpdateWatchedCountLabel()
    {
        int enabledCount = _engine.Settings.WatchedApps.Count(a => a.Enabled);
        WatchedCountText.Text = _engine.Settings.WatchAllOtherApps
            ? "All apps active"
            : $"{enabledCount} active";
    }

    private void AddCustomApp(string rawInput, string? friendlyDisplayName = null)
    {
        string norm = AppSettings.NormalizeProcessName(rawInput);
        if (string.IsNullOrWhiteSpace(norm))
            return;

        if (AppSettings.IsSpotifyProcess(norm))
        {
            System.Windows.MessageBox.Show(
                "Spotify is the target app being ducked and cannot be added as a trigger app.",
                "Spotify Ducker",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _engine.UpdateSettings(s =>
        {
            var existing = s.WatchedApps.FirstOrDefault(w => string.Equals(w.ProcessPattern, norm, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Enabled = true;
            }
            else
            {
                s.WatchedApps.Insert(0, new WatchedAppEntry
                {
                    ProcessPattern = norm,
                    DisplayName = string.IsNullOrWhiteSpace(friendlyDisplayName) ? norm : friendlyDisplayName,
                    Enabled = true,
                    IsDefaultPreset = false
                });
            }
        });

        CustomAppInput.Text = string.Empty;
        _lastRunningAppsSignature = string.Empty;
        RebuildWatchedAppsList();
    }

    // Event Handlers
    private void MasterEnableToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || _engine is null) return;
        bool enabled = MasterEnableToggle.IsChecked == true;
        _engine.UpdateSettings(s => s.IsEnabled = enabled);
        PowerStateLabel.Text = enabled ? "ACTIVE" : "OFF";
        PowerStateLabel.Foreground = enabled ? BrushGreen : BrushMuted;
    }

    private void ModeSmoothDuck_Click(object sender, MouseButtonEventArgs e) => SetMode(DuckerMode.SmoothDuck);
    private void ModeAutoPause_Click(object sender, MouseButtonEventArgs e) => SetMode(DuckerMode.AutoPause);
    private void ModeFadePause_Click(object sender, MouseButtonEventArgs e) => SetMode(DuckerMode.FadeAndPause);

    private void SetMode(DuckerMode mode)
    {
        _engine.UpdateSettings(s => s.Mode = mode);
        UpdateModeCardsVisual(mode);
    }

    private void DuckVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || DuckVolValueText is null) return;
        int pct = (int)Math.Round(DuckVolumeSlider.Value);
        DuckVolValueText.Text = $"{pct}%";
        _engine.UpdateSettings(s => s.DuckVolume = pct / 100.0);
    }

    private void HoldDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || HoldDelayValueText is null) return;
        int ms = (int)Math.Round(HoldDelaySlider.Value);
        HoldDelayValueText.Text = $"{ms / 1000.0:0.0} s";
        _engine.UpdateSettings(s => s.HoldDelayMs = ms);
    }

    private void FadeOutSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || FadeOutValueText is null) return;
        int ms = (int)Math.Round(FadeOutSlider.Value);
        FadeOutValueText.Text = $"{ms} ms";
        _engine.UpdateSettings(s => s.FadeOutMs = ms);
    }

    private void FadeInSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || FadeInValueText is null) return;
        int ms = (int)Math.Round(FadeInSlider.Value);
        FadeInValueText.Text = $"{ms} ms";
        _engine.UpdateSettings(s => s.FadeInMs = ms);
    }

    private void ThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || ThresholdValueText is null) return;
        double pct = Math.Round(ThresholdSlider.Value, 1);
        ThresholdValueText.Text = $"{pct:0.0}%";
        _engine.UpdateSettings(s => s.AudioThreshold = pct / 100.0);
        UpdateThresholdMarkerPosition();
    }

    private void WatchAllToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi) return;
        bool all = WatchAllToggle.IsChecked == true;
        _engine.UpdateSettings(s => s.WatchAllOtherApps = all);
        _lastRunningAppsSignature = string.Empty;
        RebuildWatchedAppsList();
    }

    private void AddCustomAppBtn_Click(object sender, RoutedEventArgs e)
    {
        AddCustomApp(CustomAppInput.Text);
    }

    private void CustomAppInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddCustomApp(CustomAppInput.Text);
            e.Handled = true;
        }
    }

    private void BrowseExeBtn_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select an application to watch",
            Filter = "Applications (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            string fileName = System.IO.Path.GetFileNameWithoutExtension(dialog.FileName);
            AddCustomApp(fileName, fileName);
        }
    }

    private void StartWithWindowsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi) return;
        StartupService.SetStartupEnabled(StartWithWindowsCheck.IsChecked == true);
    }

    private void MinimizeToTrayCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi) return;
        _engine.UpdateSettings(s => s.MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true);
    }

    private void RestoreNowBtn_Click(object sender, RoutedEventArgs e)
    {
        _engine.RestoreSpotifyImmediately();
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowRealClose && _engine.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            if (!_hasShownTrayHint)
            {
                _hasShownTrayHint = true;
                _trayIcon.ShowBalloon("Spotify Ducker is still running", "Minimized to system tray. Right-click the tray icon to quit.");
            }
            return;
        }

        if (!_allowRealClose)
        {
            e.Cancel = true;
            _exitAction();
        }
    }
}
