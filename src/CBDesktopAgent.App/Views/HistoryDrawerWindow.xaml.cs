using System.Windows;
using CBDesktopAgent.Core.Localization;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.App.Views;

public partial class HistoryDrawerWindow : Window
{
    private readonly MemoryStore _memory;
    private readonly LocalizationService? _loc;
    private readonly Action<string>? _onLangChanged;

    public HistoryDrawerWindow(MemoryStore memory, LocalizationService? loc = null)
    {
        InitializeComponent();
        _memory = memory;
        _loc = loc;
        if (_loc != null)
        {
            ApplyLocalization();
            _onLangChanged = _ => Dispatcher.BeginInvoke(ApplyLocalization);
            _loc.LanguageChanged += _onLangChanged;
            Closed += (_, _) =>
            {
                if (_onLangChanged != null)
                    _loc.LanguageChanged -= _onLangChanged;
            };
        }
        LoadData();
    }

    private void ApplyLocalization()
    {
        if (_loc == null) return;
        FlowDirection = _loc.CurrentFlowDirection;
        Title = $"{_loc["app_title"]} — {_loc["tray_history"]}";
        LblHistoryHeader.Text = _loc["history_header"];
        BtnRefreshHistory.Content = _loc["btn_refresh"];
    }

    private void LoadData()
    {
        _ = Task.Run(() => _memory.GetRecentTasks(60)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => { if (IsLoaded || IsVisible) LstHistory.ItemsSource = t.Result; });
        }, TaskScheduler.Default);
    }
    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => LoadData();
}
