using System.Drawing;
using System.Windows.Forms;
using GoingDark.Core;
using GoingDark.Core.Diagnostics;

namespace GoingDark.UI;

/// <summary>
/// Tray presence and menu. Uses the WinForms NotifyIcon because it is the only supported way
/// to put an icon in the notification area from a WPF process.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _goDarkItem;
    private readonly ToolStripMenuItem _restoreItem;

    public event Action? OpenRequested;
    public event Action? GoDarkRequested;
    public event Action? RestoreRequested;
    public event Action? RescanRequested;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new ConsoleMenuRenderer(),
            BackColor = Color.FromArgb(8, 13, 17),
            ForeColor = Color.FromArgb(185, 212, 200),
            ShowImageMargin = false
        };

        var header = new ToolStripMenuItem("GOING DARK")
        {
            Enabled = false,
            Font = new Font("Consolas", 9f, System.Drawing.FontStyle.Bold)
        };
        _statusItem = new ToolStripMenuItem("Scanning...") { Enabled = false };
        _goDarkItem = new ToolStripMenuItem("GO DARK", null, (_, _) => GoDarkRequested?.Invoke());
        _restoreItem = new ToolStripMenuItem("RESTORE RGB", null, (_, _) => RestoreRequested?.Invoke());
        var rescan = new ToolStripMenuItem("RESCAN DEVICES", null, (_, _) => RescanRequested?.Invoke());
        var open = new ToolStripMenuItem("OPEN", null, (_, _) => OpenRequested?.Invoke());
        var exit = new ToolStripMenuItem("EXIT", null, (_, _) => ExitRequested?.Invoke());

        menu.Items.AddRange(new ToolStripItem[]
        {
            header,
            _statusItem,
            new ToolStripSeparator(),
            _goDarkItem,
            _restoreItem,
            rescan,
            new ToolStripSeparator(),
            open,
            exit
        });

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Visible = true,
            Text = "GOING DARK",
            ContextMenuStrip = menu
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    private static Icon LoadIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/going-dark.ico");
            var stream = System.Windows.Application.GetResourceStream(uri)?.Stream;
            if (stream is not null) return new Icon(stream, new Size(16, 16));
        }
        catch (Exception ex)
        {
            DiagLog.Debug("Tray", $"could not load the embedded icon ({ex.GetType().Name}), falling back");
        }

        try
        {
            return Icon.ExtractAssociatedIcon(AppPaths.ExecutablePath) ?? SystemIcons.Application;
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    /// <summary>Reflect the current system state in the tray menu and tooltip.</summary>
    public void UpdateState(bool systemDark, int controllable, bool busy)
    {
        var state = busy ? "Working..."
            : systemDark ? "● System Dark"
            : controllable > 0 ? $"○ {controllable} device(s) ready"
            : "○ No RGB detected";

        _statusItem.Text = state;
        _goDarkItem.Enabled = !busy && controllable > 0;
        _restoreItem.Enabled = !busy && controllable > 0;

        var tip = $"GOING DARK - {state.TrimStart('●', '○', ' ')}";
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    /// <summary>Flat dark renderer so the tray menu matches the console.</summary>
    private sealed class ConsoleMenuRenderer() : ToolStripProfessionalRenderer(new ConsoleColours())
    {
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled
                ? Color.FromArgb(185, 212, 200)
                : Color.FromArgb(84, 110, 104);
            e.TextFont = new Font("Consolas", 8.5f);
            base.OnRenderItemText(e);
        }
    }

    private sealed class ConsoleColours : ProfessionalColorTable
    {
        public override Color MenuItemSelected => Color.FromArgb(16, 32, 30);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(16, 32, 30);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(16, 32, 30);
        public override Color MenuItemBorder => Color.FromArgb(0, 255, 156);
        public override Color MenuBorder => Color.FromArgb(21, 36, 44);
        public override Color ToolStripDropDownBackground => Color.FromArgb(8, 13, 17);
        public override Color ImageMarginGradientBegin => Color.FromArgb(8, 13, 17);
        public override Color ImageMarginGradientMiddle => Color.FromArgb(8, 13, 17);
        public override Color ImageMarginGradientEnd => Color.FromArgb(8, 13, 17);
        public override Color SeparatorDark => Color.FromArgb(21, 36, 44);
        public override Color SeparatorLight => Color.FromArgb(21, 36, 44);
    }
}
