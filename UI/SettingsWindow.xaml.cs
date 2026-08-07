using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using GoingDark.Core;
using GoingDark.Core.Settings;

namespace GoingDark.UI;

public partial class SettingsWindow : Window
{
    public AppSettings Result { get; private set; }

    public SettingsWindow(AppSettings settings)
    {
        Result = settings;
        InitializeComponent();

        StartWithWindowsBox.IsChecked = settings.StartWithWindows || StartupRegistry.IsEnabled();
        AutoDarkBox.IsChecked = settings.AutoDarkOnStartup;
        MinimiseToTrayBox.IsChecked = settings.MinimizeToTray;
        StartMinimisedBox.IsChecked = settings.StartMinimized;
        ConfirmRestoreBox.IsChecked = settings.ConfirmBeforeRestore;
        SoundBox.IsChecked = settings.SoundEffects;

        (settings.Accent switch
        {
            AccentColor.Cyan => AccentCyan,
            AccentColor.Purple => AccentPurple,
            AccentColor.Red => AccentRed,
            _ => AccentGreen
        }).IsChecked = true;

        (settings.Animation switch
        {
            AnimationLevel.Low => AnimLow,
            AnimationLevel.High => AnimHigh,
            _ => AnimMedium
        }).IsChecked = true;

        (settings.Backend switch
        {
            BackendMode.OpenRgbOnly => BackendOpenRgb,
            BackendMode.VendorOnly => BackendVendor,
            _ => BackendAuto
        }).IsChecked = true;

        DataPathText.Text = AppPaths.DataDirectory +
                            (AppPaths.IsPortableData
                                ? "   (portable - next to the executable)"
                                : "   (per-user - the executable's folder is not writable)");
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var wantsStartup = StartWithWindowsBox.IsChecked == true;

        Result.AutoDarkOnStartup = AutoDarkBox.IsChecked == true;
        Result.MinimizeToTray = MinimiseToTrayBox.IsChecked == true;
        Result.StartMinimized = StartMinimisedBox.IsChecked == true;
        Result.ConfirmBeforeRestore = ConfirmRestoreBox.IsChecked == true;
        Result.SoundEffects = SoundBox.IsChecked == true;

        Result.Accent = AccentCyan.IsChecked == true ? AccentColor.Cyan
            : AccentPurple.IsChecked == true ? AccentColor.Purple
            : AccentRed.IsChecked == true ? AccentColor.Red
            : AccentColor.Green;

        Result.Animation = AnimLow.IsChecked == true ? AnimationLevel.Low
            : AnimHigh.IsChecked == true ? AnimationLevel.High
            : AnimationLevel.Medium;

        Result.Backend = BackendOpenRgb.IsChecked == true ? BackendMode.OpenRgbOnly
            : BackendVendor.IsChecked == true ? BackendMode.VendorOnly
            : BackendMode.Automatic;

        // Touch the Run key only when the choice actually changed.
        if (wantsStartup != StartupRegistry.IsEnabled())
        {
            if (StartupRegistry.Set(wantsStartup, out var error))
            {
                Result.StartWithWindows = wantsStartup;
            }
            else
            {
                ConfirmDialog.Show(this, "STARTUP",
                    $"Windows would not accept the startup change: {error}", "OK", null);
                Result.StartWithWindows = StartupRegistry.IsEnabled();
            }
        }
        else
        {
            Result.StartWithWindows = wantsStartup;
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = AppPaths.DataDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ConfirmDialog.Show(this, "DATA FOLDER", $"Could not open the folder: {ex.Message}", "OK", null);
        }
    }
}
