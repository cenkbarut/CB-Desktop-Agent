using System.Windows;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.App.Views;

public partial class HistoryDrawerWindow : Window
{
    private readonly MemoryStore _memory;

    public HistoryDrawerWindow(MemoryStore memory)
    {
        InitializeComponent();
        _memory = memory;
        LoadData();
    }

    private void LoadData() => LstHistory.ItemsSource = _memory.GetRecentTasks(60);
    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => LoadData();
}
