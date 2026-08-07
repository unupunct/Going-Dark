using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using GoingDark.Core;
using GoingDark.Core.Diagnostics;

namespace GoingDark.UI;

public partial class LogWindow : Window
{
    private readonly StringBuilder _buffer = new();

    public LogWindow()
    {
        InitializeComponent();

        foreach (var entry in DiagLog.Snapshot()) _buffer.AppendLine(entry.Format());
        LogText.Text = _buffer.ToString();
        PathText.Text = AppPaths.LogFile;

        DiagLog.EntryAdded += OnEntryAdded;
        Closed += (_, _) => DiagLog.EntryAdded -= OnEntryAdded;
        Loaded += (_, _) => Scroller.ScrollToEnd();
    }

    private void OnEntryAdded(LogEntry entry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _buffer.AppendLine(entry.Format());
            LogText.Text = _buffer.ToString();
            Scroller.ScrollToEnd();
        });
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_buffer.ToString()); }
        catch (Exception ex) { DiagLog.Warn("UI", $"clipboard copy failed: {ex.Message}"); }
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(AppPaths.LogFile))
            {
                ConfirmDialog.Show(this, "LOG FILE",
                    "No log file has been written - the data folder is not writable.", "OK", null);
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = AppPaths.LogFile, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ConfirmDialog.Show(this, "LOG FILE", $"Could not open the log: {ex.Message}", "OK", null);
        }
    }
}
