using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GoingDark.Core;
using GoingDark.Core.Cli;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Engine;
using GoingDark.Core.Models;
using GoingDark.Core.Settings;
using GoingDark.UI;

namespace GoingDark;

public partial class App : Application
{
    private const string Src = "App";
    private const string InstanceMutexName = @"Local\GoingDark.SingleInstance";
    private const string ShowWindowEventName = @"Local\GoingDark.ShowWindow";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private RgbOrchestrator? _orchestrator;
    private TrayIconManager? _tray;
    private MainWindow? _main;
    private AppSettings _settings = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var options = CliOptions.Parse(e.Args);

        if (options.IsHeadless)
        {
            var code = await CommandLineHost.RunAsync(options).ConfigureAwait(false);
            Environment.Exit(code);
            return;
        }

        InstallExceptionHandlers();

        if (!ClaimSingleInstance())
        {
            // Another copy owns the tray - wake it up and step aside.
            try { EventWaitHandle.OpenExisting(ShowWindowEventName).Set(); } catch { /* ignored */ }
            Shutdown(0);
            return;
        }

        _settings = AppSettings.Load();
        _settings.StartWithWindows = StartupRegistry.IsEnabled();

        DiagLog.Info(Src, $"GOING DARK {BuildInfo.Version} starting" +
                          (Elevation.IsElevated ? " (elevated)" : "") +
                          $" - data in {AppPaths.DataDirectory}");

        _orchestrator = new RgbOrchestrator(_settings);
        _main = new MainWindow(_orchestrator, _settings);
        _main.ExitRequested += ExitApplication;

        if (options.SelfTest)
        {
            await SelfTestAndExitAsync(options.SelfTestOperations).ConfigureAwait(false);
            return;
        }

        if (options.RenderTo is not null)
        {
            await RenderAndExitAsync(options.RenderTo, options.RenderDark).ConfigureAwait(false);
            return;
        }

        SetUpTray();

        var startHidden = options.StartInTray || _settings.StartMinimized;
        if (startHidden)
        {
            DiagLog.Info(Src, "starting minimised to tray");
            _main.Show();
            _main.Hide();

            // Give the startup scan time to finish, then hand the pages back to Windows.
            var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            settle.Tick += (_, _) =>
            {
                settle.Stop();
                MemoryTrimmer.Trim("startup settle");
            };
            settle.Start();
        }
        else
        {
            _main.Show();
        }
    }

    // ------------------------------------------------------------------ tray

    private void SetUpTray()
    {
        try
        {
            _tray = new TrayIconManager();
            _tray.OpenRequested += ShowMainWindow;
            _tray.GoDarkRequested += () => Dispatcher.BeginInvoke(async () =>
            {
                if (_main is not null) await _main.GoDarkFromTrayAsync();
                RefreshTray();
            });
            _tray.RestoreRequested += () => Dispatcher.BeginInvoke(async () =>
            {
                if (_main is not null) await _main.RestoreFromTrayAsync();
                RefreshTray();
            });
            _tray.RescanRequested += () => Dispatcher.BeginInvoke(async () =>
            {
                if (_main is not null) await _main.RescanFromTrayAsync();
                RefreshTray();
            });
            _tray.ExitRequested += ExitApplication;

            var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            refresh.Tick += (_, _) => RefreshTray();
            refresh.Start();
        }
        catch (Exception ex)
        {
            DiagLog.Warn(Src, $"tray icon unavailable: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void RefreshTray()
    {
        if (_tray is null || _orchestrator is null) return;
        var controllable = _orchestrator.Map?.ControllableCount ?? 0;
        _tray.UpdateState(_orchestrator.SystemIsDark, controllable, busy: false);
    }

    private void ShowMainWindow()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_main is null) return;
            _main.Show();
            if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
            _main.Activate();
        });
    }

    // ------------------------------------------------------------------ single instance

    private bool ClaimSingleInstance()
    {
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var createdNew);
            if (!createdNew) return false;

            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            var thread = new Thread(() =>
            {
                while (_showWindowEvent is not null && _showWindowEvent.WaitOne())
                {
                    ShowMainWindow();
                }
            })
            {
                IsBackground = true,
                Name = "GoingDark.ShowWindowListener"
            };
            thread.Start();
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Debug(Src, $"single-instance guard unavailable ({ex.GetType().Name}) - continuing");
            return true;
        }
    }

    // ------------------------------------------------------------------ verification hook

    /// <summary>
    /// <c>--render &lt;path&gt;</c>: draw the main window offscreen into a PNG and quit.
    /// Renders the application's own visual tree only - it never captures the screen.
    /// </summary>
    private async Task RenderAndExitAsync(string path, bool goDarkFirst)
    {
        try
        {
            _main!.Show();
            _main.Opacity = 0;
            await Task.Delay(3500).ConfigureAwait(true);

            if (goDarkFirst)
            {
                await _main.GoDarkFromTrayAsync().ConfigureAwait(true);
                await Task.Delay(1200).ConfigureAwait(true);
            }

            _main.Opacity = 1;
            _main.UpdateLayout();

            var width = (int)Math.Ceiling(_main.ActualWidth);
            var height = (int)Math.Ceiling(_main.ActualHeight);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(_main);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            await using (var stream = File.Create(path)) encoder.Save(stream);

            DiagLog.Info(Src, $"rendered {width}x{height} to {path}");
        }
        catch (Exception ex)
        {
            DiagLog.Error(Src, "render failed", ex);
        }
        finally
        {
            ExitApplication();
        }
    }

    /// <summary>
    /// <c>--selftest</c>: build, show and lay out every window in the application and report
    /// anything that threw. Exists so a release can be verified without driving the desktop.
    /// </summary>
    private async Task SelfTestAndExitAsync(bool withOperations)
    {
        var failures = 0;

        void Check(string name, Action action)
        {
            try
            {
                action();
                DiagLog.Info("SelfTest", $"{name}: OK");
            }
            catch (Exception ex)
            {
                failures++;
                DiagLog.Error("SelfTest", $"{name}: FAILED", ex);
            }
        }

        async Task CheckAsync(string name, Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(true);
                DiagLog.Info("SelfTest", $"{name}: OK");
            }
            catch (Exception ex)
            {
                failures++;
                DiagLog.Error("SelfTest", $"{name}: FAILED", ex);
            }
        }

        Check("MainWindow", () =>
        {
            _main!.Show();
            _main.UpdateLayout();
        });

        await Task.Delay(3000).ConfigureAwait(true);

        Check("MainWindow after scan", () =>
        {
            _main!.UpdateLayout();
            if (_main.ActualWidth < 100 || _main.ActualHeight < 100)
                throw new InvalidOperationException($"window measured {_main.ActualWidth}x{_main.ActualHeight}");
        });

        Check("SettingsWindow", () =>
        {
            var w = new SettingsWindow(_settings.Clone()) { Owner = _main, ShowInTaskbar = false };
            w.Show();
            w.UpdateLayout();
            w.Close();
        });

        Check("LogWindow", () =>
        {
            var w = new LogWindow { Owner = _main };
            w.Show();
            w.UpdateLayout();
            w.Close();
        });

        Check("OpenRgbInfoWindow", () =>
        {
            var w = new OpenRgbInfoWindow(_orchestrator!) { Owner = _main };
            w.Show();
            w.UpdateLayout();
            w.Close();
        });

        Check("TrayIconManager", () =>
        {
            using var tray = new TrayIconManager();
            tray.UpdateState(systemDark: false, controllable: 3, busy: false);
        });

        Check("Accent switching", () =>
        {
            foreach (var accent in Enum.GetValues<AccentColor>())
            {
                var s = _settings.Clone();
                s.Accent = accent;
                _main!.ApplySettings(s);
                _main.UpdateLayout();
            }
            _main!.ApplySettings(_settings);
        });

        if (withOperations)
        {
            // Drive the same methods the GO DARK and RESTORE RGB buttons call, so the UI wiring
            // is exercised end to end and not just the engine underneath it.
            var noPrompt = _settings.Clone();
            noPrompt.ConfirmBeforeRestore = false;
            _main!.ApplySettings(noPrompt);

            await CheckAsync("GO DARK through the UI", async () =>
            {
                await _main.GoDarkFromTrayAsync().ConfigureAwait(true);
                if (_orchestrator!.Map is { ControllableCount: > 0 } map &&
                    map.Controllable.All(d => d.Status != DeviceStatus.Dark))
                    throw new InvalidOperationException("no device reported itself dark");
            });

            await CheckAsync("RESTORE RGB through the UI", () => _main.RestoreFromTrayAsync());

            await CheckAsync("RESCAN through the UI", () => _main.RescanFromTrayAsync());

            _main.ApplySettings(_settings);
        }

        DiagLog.Info("SelfTest", failures == 0
            ? "all checks passed"
            : $"{failures} check(s) FAILED");

        try { _main?.ShutdownForReal(); } catch { /* ignored */ }
        try { _orchestrator?.Dispose(); } catch { /* ignored */ }
        Environment.Exit(failures == 0 ? 0 : 4);
    }

    // ------------------------------------------------------------------ shutdown

    private void ExitApplication()
    {
        DiagLog.Info(Src, "shutting down");
        try { _main?.ShutdownForReal(); } catch { /* ignored */ }
        try { _tray?.Dispose(); } catch { /* ignored */ }
        try { _orchestrator?.Dispose(); } catch { /* ignored */ }
        try { _showWindowEvent?.Dispose(); } catch { /* ignored */ }
        try { _instanceMutex?.ReleaseMutex(); } catch { /* ignored */ }
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _tray?.Dispose(); } catch { /* ignored */ }
        try { _orchestrator?.Dispose(); } catch { /* ignored */ }
        base.OnExit(e);
    }

    // ------------------------------------------------------------------ safety net

    private void InstallExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            DiagLog.Error(Src, "unhandled UI exception", args.Exception);
            args.Handled = true;
            try
            {
                if (_main is { IsVisible: true })
                {
                    ConfirmDialog.Show(_main, "UNEXPECTED ERROR",
                        $"{args.Exception.GetType().Name}: {args.Exception.Message}\n\n" +
                        "GOING DARK stayed running. The diagnostic log has the detail.", "OK", null);
                }
            }
            catch { /* never fail inside the failure handler */ }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                DiagLog.Error(Src, "unhandled background exception", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DiagLog.Error(Src, "unobserved task exception", args.Exception);
            args.SetObserved();
        };
    }
}
