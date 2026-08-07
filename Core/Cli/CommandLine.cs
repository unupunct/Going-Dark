using System.Runtime.InteropServices;
using System.Text;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Engine;
using GoingDark.Core.Models;
using GoingDark.Core.Settings;

namespace GoingDark.Core.Cli;

public enum CliCommand
{
    None,
    Dark,
    Restore,
    Scan,
    Status,
    Help,
    Version
}

public sealed class CliOptions
{
    public CliCommand Command { get; set; } = CliCommand.None;
    public bool Silent { get; set; }
    public bool StartInTray { get; set; }
    public int HoldSeconds { get; set; }

    /// <summary>Optional report file, for schedulers and RMM tools that cannot read stdout.</summary>
    public string? OutputFile { get; set; }

    /// <summary>Internal: render the main window offscreen to a PNG and exit. Used for build verification.</summary>
    public string? RenderTo { get; set; }

    /// <summary>Internal: go dark before rendering, so the dark-state UI can be verified.</summary>
    public bool RenderDark { get; set; }

    /// <summary>Internal: construct and lay out every window, report any failure, exit.</summary>
    public bool SelfTest { get; set; }

    /// <summary>Internal: let the self-test also run a real dark + restore cycle.</summary>
    public bool SelfTestOperations { get; set; }

    public bool IsHeadless => Command is not (CliCommand.None);

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i].Trim();
            var normalised = arg.TrimStart('-', '/').ToLowerInvariant();

            switch (normalised)
            {
                case "dark":
                case "godark":
                case "off":
                    options.Command = CliCommand.Dark;
                    break;
                case "restore":
                case "on":
                    options.Command = CliCommand.Restore;
                    break;
                case "scan":
                    options.Command = CliCommand.Scan;
                    break;
                case "status":
                    options.Command = CliCommand.Status;
                    break;
                case "help":
                case "?":
                case "h":
                    options.Command = CliCommand.Help;
                    break;
                case "version":
                case "v":
                    options.Command = CliCommand.Version;
                    break;
                case "silent":
                case "quiet":
                    options.Silent = true;
                    break;
                case "tray":
                case "minimized":
                case "minimised":
                    options.StartInTray = true;
                    break;
                case "hold":
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out var seconds))
                    {
                        options.HoldSeconds = Math.Clamp(seconds, 0, 86400);
                        i++;
                    }
                    else
                    {
                        options.HoldSeconds = 30;
                    }
                    break;
                case "render":
                    if (i + 1 < args.Length)
                    {
                        options.RenderTo = args[i + 1];
                        i++;
                    }
                    break;
                case "render-dark":
                    options.RenderDark = true;
                    break;
                case "selftest":
                case "self-test":
                    options.SelfTest = true;
                    break;
                case "with-operations":
                    options.SelfTestOperations = true;
                    break;
                case "out":
                case "output":
                    if (i + 1 < args.Length)
                    {
                        options.OutputFile = args[i + 1];
                        i++;
                    }
                    break;
                default:
                    if (normalised.StartsWith("hold=") && int.TryParse(normalised[5..], out var s2))
                        options.HoldSeconds = Math.Clamp(s2, 0, 86400);
                    break;
            }
        }

        return options;
    }
}

/// <summary>
/// Headless entry point. Performs exactly the same hardware operations as the GUI - there is no
/// separate "CLI implementation" of going dark, both call <see cref="RgbOrchestrator"/>.
/// </summary>
public static class CommandLineHost
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    private static bool _console;
    private static bool _attached;
    private static bool _silent;
    private static StreamWriter? _fileWriter;

    public static async Task<int> RunAsync(CliOptions options)
    {
        _silent = options.Silent;
        OpenOutput(options);

        try
        {
            switch (options.Command)
            {
                case CliCommand.Help:
                    PrintHelp();
                    return ExitCodes.Success;
                case CliCommand.Version:
                    Write($"GOING DARK {BuildInfo.Version}");
                    return ExitCodes.Success;
            }

            var settings = AppSettings.Load();
            using var orchestrator = new RgbOrchestrator(settings);

            Header();

            switch (options.Command)
            {
                case CliCommand.Scan:
                {
                    var map = await orchestrator.ScanAsync(null, CancellationToken.None).ConfigureAwait(false);
                    PrintBackends(map);
                    PrintDevices(map);
                    Write("");
                    Write($"  {map.ControllableCount} controllable device(s), " +
                          $"{map.UncontrollableCount} without a control backend");
                    return map.ControllableCount > 0 ? ExitCodes.Success
                        : map.AnyBackendAvailable ? ExitCodes.NoRgbDetected
                        : ExitCodes.BackendUnavailable;
                }

                case CliCommand.Status:
                {
                    var report = await orchestrator.GetStatusAsync(CancellationToken.None).ConfigureAwait(false);
                    PrintBackends(orchestrator.Map!);
                    PrintDevices(orchestrator.Map!);
                    PrintReport(report);
                    return report.ExitCode;
                }

                case CliCommand.Dark:
                {
                    var report = await orchestrator
                        .GoDarkAsync(emergency: false, null, CancellationToken.None)
                        .ConfigureAwait(false);
                    PrintDevices(orchestrator.Map!);
                    PrintReport(report);
                    await HoldAsync(options, report).ConfigureAwait(false);
                    return report.ExitCode;
                }

                case CliCommand.Restore:
                {
                    var report = await orchestrator
                        .RestoreAsync(null, CancellationToken.None)
                        .ConfigureAwait(false);
                    PrintDevices(orchestrator.Map!);
                    PrintReport(report);
                    return report.ExitCode;
                }

                default:
                    PrintHelp();
                    return ExitCodes.Success;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Error("CLI", "command failed", ex);
            Write($"  ERROR: {ex.GetType().Name}: {ex.Message}");
            return ExitCodes.OperationFailed;
        }
        finally
        {
            CloseOutput();
        }
    }

    private static async Task HoldAsync(CliOptions options, OperationReport report)
    {
        if (report.SessionHeld == 0) return;

        if (options.HoldSeconds <= 0)
        {
            Write("");
            Write($"  NOTE: {report.SessionHeld} device(s) are held dark by a vendor SDK session and will");
            Write("        revert as soon as this process exits. Use --hold <seconds> to keep them dark,");
            Write("        or run the GUI in the tray.");
            return;
        }

        Write($"  Holding vendor SDK sessions for {options.HoldSeconds}s...");
        await Task.Delay(TimeSpan.FromSeconds(options.HoldSeconds)).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ output

    /// <summary>
    /// A WinExe has no console of its own. Two cases have to work: the output is redirected to a
    /// pipe or file (the standard-output handle is already inherited and usable), or the process
    /// was launched from an interactive shell (attach to that shell's console).
    /// </summary>
    private static void OpenOutput(CliOptions options)
    {
        try
        {
            if (!TryBindStandardOutput() && AttachConsole(AttachParentProcess))
            {
                _attached = true;
                TryBindStandardOutput();
            }
        }
        catch
        {
            _console = false;
        }

        if (string.IsNullOrWhiteSpace(options.OutputFile)) return;

        try
        {
            _fileWriter = new StreamWriter(options.OutputFile!, append: false, new UTF8Encoding(false))
            {
                AutoFlush = true
            };
        }
        catch (Exception ex)
        {
            DiagLog.Warn("CLI", $"could not open --out file: {ex.Message}");
        }
    }

    private static bool TryBindStandardOutput()
    {
        try
        {
            var stream = Console.OpenStandardOutput();
            if (stream == Stream.Null) return false;
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            Console.SetOut(writer);
            _console = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CloseOutput()
    {
        try
        {
            if (_console)
            {
                Write("");
                Console.Out.Flush();
            }
            _fileWriter?.Flush();
            _fileWriter?.Dispose();
            _fileWriter = null;
            if (_attached) FreeConsole();
        }
        catch { /* nothing useful to do while shutting down */ }
    }

    private static void Write(string line)
    {
        if (_silent) return;
        if (_console)
        {
            try { Console.WriteLine(line); } catch { /* the console went away */ }
        }
        try { _fileWriter?.WriteLine(line); } catch { /* ignored */ }
    }

    private static void Header()
    {
        Write("");
        Write($"  GOING DARK {BuildInfo.Version} - RGB CONTROL SYSTEM");
        Write("  " + new string('-', 66));
    }

    private static void PrintBackends(CapabilityMap map)
    {
        Write("");
        Write("  BACKENDS");
        foreach (var b in map.Backends)
        {
            var count = b.DeviceCount > 0 ? $"{b.DeviceCount} dev" : "";
            Write($"    {b.DisplayName,-24} {b.StateLabel,-14} {count,-8} {Trim(b.Detail, 60)}");
        }
    }

    private static void PrintDevices(CapabilityMap map)
    {
        Write("");
        Write("  DEVICES");
        if (map.Devices.Count == 0)
        {
            Write("    (none)");
            return;
        }

        foreach (var d in map.Devices.OrderBy(d => d.CanTurnOff ? 0 : 1).ThenBy(d => (int)d.Kind))
        {
            var status = d.Status == DeviceStatus.Dark && d.SessionHeld ? "DARK*" : d.Status.ToString().ToUpperInvariant();
            Write($"    {d.KindLabel,-14} {Trim(d.DeviceName, 34),-34} {status,-12} {d.BackendName}");
            if (d.ErrorMessage is not null) Write($"      -> {Trim(d.ErrorMessage, 76)}");
        }
    }

    private static void PrintReport(OperationReport report)
    {
        Write("");
        Write($"  {report.Title}");
        Write($"  {report.Detail}");
        foreach (var notice in report.Notices) Write($"  NOTE: {notice}");
        if (report.SessionHeld > 0)
            Write($"  NOTE: {report.SessionHeld} device(s) marked DARK* revert when this process exits.");
        Write("");
        Write(report.Restored > 0
            ? $"  {report.Restored} device(s) restored, {report.Failed} failed, " +
              $"{report.Unsupported} unsupported   [{report.Duration.TotalSeconds:0.0}s]"
            : $"  {report.Dark}/{report.TotalControllable} controllable device(s) dark, " +
              $"{report.Failed} failed, {report.Unsupported} unsupported   [{report.Duration.TotalSeconds:0.0}s]");
        Write($"  exit code {report.ExitCode}");
    }

    private static string Trim(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..(max - 1)] + "…";
    }

    private static void PrintHelp()
    {
        _silent = false;
        Write("");
        Write("  GOING DARK - RGB CONTROL SYSTEM");
        Write("  One button. One purpose. Go dark.");
        Write("");
        Write("  USAGE");
        Write("    GOING-DARK.exe                 launch the console UI");
        Write("    GOING-DARK.exe --dark          turn every controllable RGB device off");
        Write("    GOING-DARK.exe --restore       restore the lighting saved before going dark");
        Write("    GOING-DARK.exe --scan          list backends and devices, change nothing");
        Write("    GOING-DARK.exe --status        report the current state");
        Write("");
        Write("  OPTIONS");
        Write("    --silent                       suppress all output, exit code only");
        Write("    --hold <seconds>               keep vendor SDK sessions open after --dark, so");
        Write("                                   session-held devices stay dark for that long");
        Write("    --out <file>                   also write the report to a file");
        Write("    --tray                         start the UI minimised to the notification area");
        Write("    --help, --version");
        Write("");
        Write("  EXIT CODES");
        Write("    0  success             every controllable device was handled");
        Write("    1  partial success     some devices could not be controlled");
        Write("    2  no RGB detected");
        Write("    3  backend unavailable no RGB control backend is usable");
        Write("    4  operation failed");
        Write("");
        Write("  NOTES");
        Write("    --dark performs the same real hardware operation as the GUI button.");
        Write("    OpenRGB is an optional third-party backend; GOING DARK works without it and");
        Write("    never downloads or installs it.");
    }
}
