using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GoingDark.Core;
using GoingDark.Core.Backends.OpenRgb;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Engine;
using GoingDark.Core.Models;
using GoingDark.Core.Settings;

namespace GoingDark.UI;

public partial class MainWindow : Window
{
    private const string Src = "UI";

    private readonly RgbOrchestrator _orchestrator;
    private readonly ObservableCollection<DeviceRowVm> _devices = [];
    private readonly ObservableCollection<BackendRowVm> _backends = [];
    private readonly DispatcherTimer _elapsedTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private AppSettings _settings;
    private CancellationTokenSource? _operationCts;
    private Storyboard? _scanStoryboard;
    private Stopwatch? _operationClock;
    private LogWindow? _logWindow;

    private bool _busy;
    private bool _closingForReal;

    public MainWindow(RgbOrchestrator orchestrator, AppSettings settings)
    {
        _orchestrator = orchestrator;
        _settings = settings;

        InitializeComponent();

        DeviceList.ItemsSource = _devices;
        BackendList.ItemsSource = _backends;
        VersionText.Text = "v" + BuildInfo.Version;
        PrivilegeText.Text = Elevation.IsElevated ? "ADMIN" : "";

        InputBindings.Add(new KeyBinding(
            new RelayCommand(_ => { if (!_busy) _ = RunGoDarkAsync(false); }),
            Key.D, ModifierKeys.Control | ModifierKeys.Shift));

        _elapsedTimer.Tick += (_, _) =>
        {
            if (_operationClock is not null)
                ElapsedText.Text = $"{_operationClock.Elapsed.TotalSeconds:0.0}s";
        };

        ApplyAccent(_settings.Accent);
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    /// <summary>Raised when the user really wants the process gone.</summary>
    public event Action? ExitRequested;

    public bool SystemIsDark => _orchestrator.SystemIsDark;

    // ------------------------------------------------------------------ lifecycle

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await RunScanAsync().ConfigureAwait(true);

        if (_settings.AutoDarkOnStartup)
        {
            DiagLog.Info(Src, "auto dark on startup is enabled");
            await RunGoDarkAsync(false).ConfigureAwait(true);
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closingForReal || !_settings.MinimizeToTray) return;
        e.Cancel = true;
        Hide();
        DiagLog.Debug(Src, "window hidden to tray");
        MemoryTrimmer.Trim("hide to tray");
    }

    public void ShutdownForReal()
    {
        _closingForReal = true;
        _logWindow?.Close();
        Close();
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        _orchestrator.UpdateSettings(settings);
        ApplyAccent(settings.Accent);
    }

    private void ApplyAccent(AccentColor accent)
    {
        var color = accent switch
        {
            AccentColor.Cyan => Color.FromRgb(0x00, 0xE0, 0xFF),
            AccentColor.Purple => Color.FromRgb(0xB1, 0x4D, 0xFF),
            AccentColor.Red => Color.FromRgb(0xFF, 0x2D, 0x4A),
            _ => Color.FromRgb(0x00, 0xFF, 0x9C)
        };
        Application.Current.Resources["AccentColor"] = color;
    }

    // ------------------------------------------------------------------ operations

    private async Task RunScanAsync()
    {
        if (_busy) return;
        SetBusy(true, "SCANNING");
        SetStatus("SCANNING", StatusPalette.Cyan, "Detecting RGB hardware...");

        try
        {
            var progress = new Progress<PhaseUpdate>(OnPhase);
            _operationCts = new CancellationTokenSource();
            var map = await _orchestrator.ScanAsync(progress, _operationCts.Token).ConfigureAwait(true);
            RenderMap(map);
            RenderIdleStatus(map);
            PhaseText.Text = "";
        }
        catch (OperationCanceledException)
        {
            SetStatus("CANCELLED", StatusPalette.Orange, "The scan was cancelled.");
        }
        catch (Exception ex)
        {
            DiagLog.Error(Src, "scan failed", ex);
            SetStatus("SCAN ERROR", StatusPalette.Red, ex.Message);
        }
        finally
        {
            SetBusy(false, null);
            MemoryTrimmer.Trim("scan");
        }
    }

    private async Task RunGoDarkAsync(bool emergency)
    {
        if (_busy) return;
        SetBusy(true, emergency ? "EMERGENCY" : "GOING DARK");
        GoDarkLabel.Text = emergency ? "EMERGENCY..." : "GOING DARK...";
        GoDarkSubLabel.Text = "";
        SetStatus(emergency ? "EMERGENCY DARK" : "GOING DARK", StatusPalette.Cyan,
            "Scanning RGB controllers...");

        try
        {
            var progress = new Progress<PhaseUpdate>(OnPhase);
            _operationCts = new CancellationTokenSource();
            var report = await _orchestrator
                .GoDarkAsync(emergency, progress, _operationCts.Token)
                .ConfigureAwait(true);

            RenderReport(report);
            if (_settings.SoundEffects) SoundFx.PlayConfirmation(report.Outcome == OperationOutcome.Success);
        }
        catch (OperationCanceledException)
        {
            SetStatus("CANCELLED", StatusPalette.Orange, "The operation was cancelled.");
        }
        catch (Exception ex)
        {
            DiagLog.Error(Src, "go dark failed", ex);
            SetStatus("CONTROL ERROR", StatusPalette.Red, ex.Message);
        }
        finally
        {
            SetBusy(false, null);
            MemoryTrimmer.Trim("go dark");
        }
    }

    private async Task RunRestoreAsync()
    {
        if (_busy) return;

        if (_settings.ConfirmBeforeRestore)
        {
            // Triggered from the tray the window may be hidden; a modal owned by an invisible
            // window is easy to miss, so bring the console up first.
            if (!IsVisible)
            {
                Show();
                Activate();
            }

            var answer = ConfirmDialog.Show(this, "RESTORE RGB",
                "Restore the lighting configuration saved before GOING DARK turned it off?",
                "RESTORE", "CANCEL");
            if (!answer) return;
        }

        SetBusy(true, "RESTORING");
        SetStatus("RESTORING", StatusPalette.Cyan, "Restoring the saved RGB state...");

        try
        {
            var progress = new Progress<PhaseUpdate>(OnPhase);
            _operationCts = new CancellationTokenSource();
            var report = await _orchestrator.RestoreAsync(progress, _operationCts.Token).ConfigureAwait(true);
            RenderReport(report);
            if (_settings.SoundEffects) SoundFx.PlayConfirmation(report.Outcome == OperationOutcome.Success);
        }
        catch (Exception ex)
        {
            DiagLog.Error(Src, "restore failed", ex);
            SetStatus("RESTORE FAILED", StatusPalette.Red, ex.Message);
        }
        finally
        {
            SetBusy(false, null);
            MemoryTrimmer.Trim("restore");
        }
    }

    public Task GoDarkFromTrayAsync() => RunGoDarkAsync(false);
    public Task RestoreFromTrayAsync() => RunRestoreAsync();
    public Task RescanFromTrayAsync() => RunScanAsync();

    // ------------------------------------------------------------------ rendering

    private void OnPhase(PhaseUpdate update)
    {
        PhaseText.Text = update.Message;
        if (update.Phase == DarkPhase.ShuttingDown && _busy)
            GoDarkSubLabel.Text = update.Total > 0 ? $"{update.Current}/{update.Total} BACKENDS" : "";
    }

    private void RenderMap(CapabilityMap map)
    {
        _devices.Clear();
        foreach (var d in map.Devices.OrderBy(d => d.CanTurnOff ? 0 : 1).ThenBy(d => (int)d.Kind))
            _devices.Add(DeviceRowVm.From(d));

        _backends.Clear();
        foreach (var b in map.Backends) _backends.Add(BackendRowVm.From(b));

        NoDevicesText.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DeviceCountText.Text = map.UncontrollableCount > 0
            ? $"{map.ControllableCount} CONTROLLABLE / {map.UncontrollableCount} UNSUPPORTED"
            : $"{map.ControllableCount} CONTROLLABLE";

        if (map.Conflict is not null)
        {
            ConflictPanel.Visibility = Visibility.Visible;
            ConflictText.Text = map.Conflict.Message;
            ConflictParties.Text = string.Join("   |   ", map.Conflict.Parties);
        }
        else
        {
            ConflictPanel.Visibility = Visibility.Collapsed;
        }

        GoDarkButton.IsEnabled = map.ControllableCount > 0;
        EmergencyButton.IsEnabled = map.Backends.Any(b => b.CanControl);
        RestoreButton.IsEnabled = map.ControllableCount > 0;
    }

    private void RenderIdleStatus(CapabilityMap map)
    {
        if (map.ControllableCount == 0)
        {
            if (map.UncontrollableCount > 0)
            {
                SetStatus("NO CONTROL", StatusPalette.Orange,
                    $"{map.UncontrollableCount} lighting device(s) found, but no backend can control them.");
            }
            else if (!map.AnyBackendAvailable)
            {
                SetStatus("NO BACKEND", StatusPalette.Gray,
                    "No RGB control backend is available. OpenRGB is the recommended backend - " +
                    "click the OPENRGB row below for details.");
            }
            else
            {
                SetStatus("NO RGB DETECTED", StatusPalette.Gray, "No RGB-capable devices were found.");
            }
            GoDarkLabel.Text = "GO DARK";
            GoDarkSubLabel.Text = "NO DEVICES";
            return;
        }

        if (_orchestrator.SystemIsDark)
        {
            SetStatus("SYSTEM DARK", StatusPalette.Green, $"{map.ControllableCount} controllable device(s).");
            GoDarkLabel.Text = "SYSTEM IS DARK";
            GoDarkSubLabel.Text = "RUN AGAIN TO RE-APPLY";
        }
        else
        {
            SetStatus("READY", StatusPalette.Cyan,
                $"RGB hardware detected - {map.ControllableCount} controllable device(s)" +
                (map.UncontrollableCount > 0 ? $", {map.UncontrollableCount} without a backend." : "."));
            GoDarkLabel.Text = "GO DARK";
            GoDarkSubLabel.Text = $"{map.ControllableCount} DEVICE(S) READY";
        }
    }

    private void RenderReport(OperationReport report)
    {
        foreach (var device in report.Devices)
        {
            var row = _devices.FirstOrDefault(r => r.Id == device.Id);
            if (row is null)
            {
                _devices.Add(DeviceRowVm.From(device));
                continue;
            }
            row.Status = device.Status;
            row.Detail = device.Detail ?? device.ErrorMessage;
            row.SessionHeld = device.SessionHeld;
        }

        _backends.Clear();
        foreach (var b in report.Backends) _backends.Add(BackendRowVm.From(b));

        var brush = report.Outcome switch
        {
            OperationOutcome.Success => StatusPalette.Green,
            OperationOutcome.Partial => StatusPalette.Orange,
            OperationOutcome.NoDevices => StatusPalette.Gray,
            OperationOutcome.BackendUnavailable => StatusPalette.Gray,
            _ => StatusPalette.Red
        };

        var detail = report.Detail;
        if (report.SessionHeld > 0)
        {
            detail += $"  |  {report.SessionHeld} device(s) stay dark only while GOING DARK runs.";
        }
        foreach (var notice in report.Notices.Take(2)) detail += $"  |  {notice}";

        SetStatus(report.Title, brush, detail);

        var dark = report.Dark;
        var total = report.TotalControllable;

        if (report.Restored > 0)
        {
            GoDarkLabel.Text = "GO DARK";
            GoDarkSubLabel.Text = $"{report.Restored} DEVICE(S) RESTORED";
            ResetLabelColour();
        }
        else if (report.Outcome == OperationOutcome.Success && dark > 0)
        {
            GoDarkLabel.Text = "SYSTEM IS DARK";
            GoDarkSubLabel.Text = $"{dark} / {total} DEVICES OFF";
            ResetLabelColour();
        }
        else if (dark > 0)
        {
            GoDarkLabel.Text = "PARTIALLY DARK";
            GoDarkSubLabel.Text = $"{dark} / {total} DEVICES OFF";
            GoDarkLabel.Foreground = StatusPalette.Orange;
        }
        else if (total > 0 && report.Outcome == OperationOutcome.Failed)
        {
            GoDarkLabel.Text = "CONTROL ERROR";
            GoDarkSubLabel.Text = $"0 / {total} DEVICES OFF";
            GoDarkLabel.Foreground = StatusPalette.Red;
        }
        else
        {
            GoDarkLabel.Text = "GO DARK";
            GoDarkSubLabel.Text = total > 0 ? $"{total} DEVICE(S) READY" : "NO DEVICES";
            ResetLabelColour();
        }

        DeviceCountText.Text = report.Unsupported > 0
            ? $"{dark}/{total} DARK  |  {report.Unsupported} UNSUPPORTED"
            : $"{dark}/{total} DARK";

        RestoreButton.IsEnabled = total > 0;
        AnimateIllumination(_orchestrator.SystemIsDark);
        PhaseText.Text = "";
    }

    /// <summary>Put the giant label back on the accent colour after a partial or failed run.</summary>
    private void ResetLabelColour() =>
        GoDarkLabel.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

    private void SetStatus(string title, Brush brush, string detail)
    {
        StatusText.Text = title;
        StatusText.Foreground = brush;
        StatusDot.Fill = brush;
        StatusDetail.Text = detail;
    }

    private void SetBusy(bool busy, string? phase)
    {
        _busy = busy;
        GoDarkButton.IsEnabled = !busy && _devices.Any(d => d.Status != DeviceStatus.Unsupported);
        EmergencyButton.IsEnabled = !busy && _backends.Any(b => b.StateText == "AVAILABLE");
        RestoreButton.IsEnabled = !busy && _devices.Count > 0;
        RescanButton.IsEnabled = !busy;
        SettingsButton.IsEnabled = !busy;
        TryAnywayButton.IsEnabled = !busy;

        if (busy)
        {
            _operationClock = Stopwatch.StartNew();
            _elapsedTimer.Start();
            PhaseText.Text = phase ?? "";
            StartScanAnimation();
        }
        else
        {
            _elapsedTimer.Stop();
            if (_operationClock is not null)
            {
                ElapsedText.Text = $"{_operationClock.Elapsed.TotalSeconds:0.0}s";
                _operationClock = null;
            }
            StopScanAnimation();
        }
    }

    // ------------------------------------------------------------------ animation

    private void StartScanAnimation()
    {
        if (_settings.Animation == AnimationLevel.Low)
        {
            ScanLine.Opacity = 0;
            return;
        }

        StopScanAnimation();

        var seconds = _settings.Animation == AnimationLevel.High ? 1.1 : 1.8;
        var travel = Math.Max(ActualHeight, 400);

        var move = new DoubleAnimation(-140, travel, TimeSpan.FromSeconds(seconds))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(move, ScanLineTransform);
        Storyboard.SetTargetProperty(move, new PropertyPath(TranslateTransform.YProperty));

        var fade = new DoubleAnimation(0, 0.10, TimeSpan.FromMilliseconds(220));
        Storyboard.SetTarget(fade, ScanLine);
        Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));

        _scanStoryboard = new Storyboard();
        _scanStoryboard.Children.Add(move);
        _scanStoryboard.Children.Add(fade);
        _scanStoryboard.Begin();
    }

    private void StopScanAnimation()
    {
        _scanStoryboard?.Stop();
        _scanStoryboard = null;
        ScanLine.BeginAnimation(OpacityProperty, null);
        ScanLineTransform.BeginAnimation(TranslateTransform.YProperty, null);
        ScanLine.Opacity = 0;
    }

    /// <summary>Dim the console slightly once the machine is dark - the room just got darker too.</summary>
    private void AnimateIllumination(bool dark)
    {
        if (_settings.Animation == AnimationLevel.Low)
        {
            TitleGlow.Opacity = dark ? 0.18 : 0.55;
            return;
        }

        var fade = new DoubleAnimation(dark ? 0.18 : 0.55, TimeSpan.FromMilliseconds(700))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        TitleGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, fade);
    }

    // ------------------------------------------------------------------ handlers

    private async void GoDarkButton_Click(object sender, RoutedEventArgs e) => await RunGoDarkAsync(false);

    private async void EmergencyButton_Click(object sender, RoutedEventArgs e) => await RunGoDarkAsync(true);

    private async void RestoreButton_Click(object sender, RoutedEventArgs e) => await RunRestoreAsync();

    private async void RescanButton_Click(object sender, RoutedEventArgs e) => await RunScanAsync();

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_settings.Clone()) { Owner = this };
        if (window.ShowDialog() != true) return;

        var updated = window.Result;
        updated.Save();
        ApplySettings(updated);
        DiagLog.Info(Src, "settings updated");
    }

    private void LogButton_Click(object sender, RoutedEventArgs e)
    {
        if (_logWindow is { IsLoaded: true })
        {
            _logWindow.Activate();
            return;
        }
        _logWindow = new LogWindow { Owner = this };
        _logWindow.Closed += (_, _) => _logWindow = null;
        _logWindow.Show();
    }

    private void BackendRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackendRowVm vm }) return;

        if (vm.IsOpenRgb)
        {
            var window = new OpenRgbInfoWindow(_orchestrator) { Owner = this };
            if (window.ShowDialog() == true) _ = RunScanAsync();
            return;
        }

        ConfirmDialog.Show(this, vm.Name, vm.Detail ?? "No further detail available.", "OK", null);
    }

    private void MinimiseButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.MinimizeToTray) Hide();
        else ExitRequested?.Invoke();
    }
}

/// <summary>Minimal ICommand for the in-window keyboard shortcut.</summary>
internal sealed class RelayCommand(Action<object?> execute) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add { } remove { }
    }

    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute(parameter);
}
