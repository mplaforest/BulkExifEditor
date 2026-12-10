using System.Windows;
using ExifBatchEditor.Remote;

namespace ExifBatchEditor;

public partial class LogsWindow : Window
{
    public LogsWindow()
    {
        InitializeComponent();
        LogsListView.ItemsSource = ConnectionLogStore.Load();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ConnectionLogStore.Clear();
        LogsListView.ItemsSource = ConnectionLogStore.Load();
    }
}
