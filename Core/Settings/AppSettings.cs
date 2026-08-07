using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using GoingDark.Core.Diagnostics;

namespace GoingDark.Core.Settings;

public enum AccentColor { Green, Cyan, Purple, Red }

public enum AnimationLevel { Low, Medium, High }

public enum BackendMode
{
    /// <summary>Use every backend that reports itself controllable.</summary>
    Automatic,

    /// <summary>OpenRGB only - no vendor SDK sessions.</summary>
    OpenRgbOnly,

    /// <summary>Vendor SDKs only.</summary>
    VendorOnly
}

public sealed class AppSettings
{
    // General
    public bool StartWithWindows { get; set; }
    public bool AutoDarkOnStartup { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool ConfirmBeforeRestore { get; set; } = true;
    public bool StartMinimized { get; set; }

    // Appearance
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AccentColor Accent { get; set; } = AccentColor.Green;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AnimationLevel Animation { get; set; } = AnimationLevel.Medium;

    // Backends
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public BackendMode Backend { get; set; } = BackendMode.Automatic;

    /// <summary>Backend ids the user has switched off. Detection still runs; control does not.</summary>
    public List<string> DisabledBackends { get; set; } = [];

    /// <summary>Where the OpenRGB SDK server lives. Only change this if you moved it.</summary>
    public string OpenRgbHost { get; set; } = "127.0.0.1";

    public int OpenRgbPort { get; set; } = 6742;

    // Sound - off by default
    public bool SoundEffects { get; set; }

    // Optional global hotkey, off by default. The in-window Ctrl+Shift+D shortcut is always on.
    public bool GlobalHotkeyEnabled { get; set; }
    public string GlobalHotkey { get; set; } = "Ctrl+Shift+D";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static AppSettings Load()
    {
        try
        {
            var path = AppPaths.SettingsFile;
            if (!File.Exists(path)) return new AppSettings();

            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is null) return new AppSettings();

            DiagLog.Debug("Settings", $"loaded from {path}");
            return settings;
        }
        catch (Exception ex)
        {
            DiagLog.Warn("Settings", $"could not load settings ({ex.GetType().Name}), using defaults");
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, JsonOptions));
            DiagLog.Debug("Settings", "saved");
        }
        catch (Exception ex)
        {
            DiagLog.Warn("Settings", $"could not save settings: {ex.Message}");
        }
    }

    public bool IsBackendEnabled(string backendId)
    {
        if (DisabledBackends.Contains(backendId, StringComparer.OrdinalIgnoreCase)) return false;

        return Backend switch
        {
            BackendMode.OpenRgbOnly => backendId == "openrgb",
            BackendMode.VendorOnly => backendId != "openrgb",
            _ => true
        };
    }

    public AppSettings Clone() => new()
    {
        StartWithWindows = StartWithWindows,
        AutoDarkOnStartup = AutoDarkOnStartup,
        MinimizeToTray = MinimizeToTray,
        ConfirmBeforeRestore = ConfirmBeforeRestore,
        StartMinimized = StartMinimized,
        Accent = Accent,
        Animation = Animation,
        Backend = Backend,
        DisabledBackends = [.. DisabledBackends],
        OpenRgbHost = OpenRgbHost,
        OpenRgbPort = OpenRgbPort,
        SoundEffects = SoundEffects,
        GlobalHotkeyEnabled = GlobalHotkeyEnabled,
        GlobalHotkey = GlobalHotkey
    };
}

/// <summary>
/// Manages the HKCU Run entry. Only ever called from an explicit user action in Settings -
/// GOING DARK does not add itself to startup on its own.
/// </summary>
public static class StartupRegistry
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "GOING DARK";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool Set(bool enabled, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
            {
                error = "could not open the Windows Run key";
                return false;
            }

            if (enabled)
            {
                key.SetValue(ValueName, $"\"{AppPaths.ExecutablePath}\" --tray");
                DiagLog.Info("Settings", "added GOING DARK to Windows startup (per-user)");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                DiagLog.Info("Settings", "removed GOING DARK from Windows startup");
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            DiagLog.Warn("Settings", $"startup registration failed: {ex.Message}");
            return false;
        }
    }
}
