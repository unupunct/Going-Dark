using System.Windows;
using System.Windows.Input;
using GoingDark.Core.Backends.OpenRgb;
using GoingDark.Core.Engine;
using GoingDark.Core.Models;

namespace GoingDark.UI;

public partial class OpenRgbInfoWindow : Window
{
    private readonly OpenRgbBackend? _backend;

    public OpenRgbInfoWindow(RgbOrchestrator orchestrator)
    {
        InitializeComponent();

        _backend = orchestrator.Backends.OfType<OpenRgbBackend>().FirstOrDefault();
        var status = orchestrator.Map?.Backends.FirstOrDefault(b => b.BackendId == "openrgb");

        var availability = status?.Availability ?? BackendAvailability.NotInstalled;
        StateDot.Fill = StatusPalette.For(availability);
        StateText.Foreground = StatusPalette.For(availability);
        StateText.Text = status?.StateLabel ?? "NOT INSTALLED";
        DetailText.Text = status?.Detail ?? "OpenRGB was not found on this system.";

        // Only offer to start it when a real installation exists and the server is not answering.
        if (availability == BackendAvailability.InstalledNotRunning && _backend?.Installation is not null)
        {
            StartServerButton.Visibility = Visibility.Visible;
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void StartServer_Click(object sender, RoutedEventArgs e)
    {
        var installation = _backend?.Installation;
        if (installation is null) return;

        var confirmed = ConfirmDialog.Show(this, "START OPENRGB",
            $"Launch the installed OpenRGB with its SDK server enabled?\n\n{installation.ExecutablePath}",
            "LAUNCH", "CANCEL");
        if (!confirmed) return;

        OpenRgbLocator.StartServer(installation, out var message);
        ConfirmDialog.Show(this, "OPENRGB", message, "OK", null);
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
