using System.Drawing;
using System.Windows.Forms;
using CBDesktopAgent.Core.Localization;

namespace CBDesktopAgent.App.Views;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon? _ownedIcon;
    private readonly ContextMenuStrip _menu;
    private readonly System.Windows.Threading.Dispatcher? _uiDispatcher;
    private bool _disposed;
    private readonly LocalizationService _loc;
    private readonly ToolStripMenuItem _mShow;
    private readonly ToolStripMenuItem _mSettings;
    private readonly ToolStripMenuItem _mHistory;
    private readonly ToolStripMenuItem _mStop;
    private readonly ToolStripMenuItem _mExit;

    public TrayIconService(
        LocalizationService loc,
        Action onToggleOverlay,
        Action onOpenSettings,
        Action onOpenHistory,
        Action onEmergencyStop,
        Action onExit)
    {
        _loc = loc;
        _uiDispatcher = System.Windows.Application.Current?.Dispatcher;
        Icon? appIcon = null;
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                appIcon = Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }

        static void SafeRun(Action act) { try { act(); } catch { } }

        _ownedIcon = appIcon;
        _menu = new ContextMenuStrip();
        _mShow = new ToolStripMenuItem("", null, (_, _) => SafeRun(onToggleOverlay));
        _mSettings = new ToolStripMenuItem("", null, (_, _) => SafeRun(onOpenSettings));
        _mHistory = new ToolStripMenuItem("", null, (_, _) => SafeRun(onOpenHistory));
        _mStop = new ToolStripMenuItem("", null, (_, _) => SafeRun(onEmergencyStop));
        _mExit = new ToolStripMenuItem("", null, (_, _) => SafeRun(onExit));

        _menu.Items.Add(_mShow);
        _menu.Items.Add(_mSettings);
        _menu.Items.Add(_mHistory);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_mStop);
        _menu.Items.Add(_mExit);

        var v = typeof(TrayIconService).Assembly.GetName().Version;
        var ver = v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "2.3.4";
        _notifyIcon = new NotifyIcon
        {
            Icon = appIcon ?? SystemIcons.Application,
            Text = $"CB Desktop Agent v{ver}",
            Visible = true,
            ContextMenuStrip = _menu
        };
        _notifyIcon.DoubleClick += (_, _) => SafeRun(onToggleOverlay);

        RefreshLabels();
        _loc.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(string _)
    {
        if (_disposed) return;
        if (_uiDispatcher != null && !_uiDispatcher.CheckAccess())
        {
            if (!_uiDispatcher.HasShutdownStarted)
                _uiDispatcher.BeginInvoke(() => { if (!_disposed) RefreshLabels(); });
            return;
        }
        RefreshLabels();
    }

    private void RefreshLabels()
    {
        _mShow.Text = _loc["tray_show"];
        _mSettings.Text = _loc["tray_settings"];
        _mHistory.Text = _loc["tray_history"];
        _mStop.Text = _loc["tray_stop"];
        _mExit.Text = _loc["tray_exit"];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loc.LanguageChanged -= OnLanguageChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _ownedIcon?.Dispose();
    }
}
