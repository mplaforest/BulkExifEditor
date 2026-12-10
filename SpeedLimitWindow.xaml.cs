using System.Windows;
using ExifBatchEditor.Remote;

namespace ExifBatchEditor;

public partial class SpeedLimitWindow : Window
{
    private readonly TransferSettingsData _settings;

    public SpeedLimitWindow()
    {
        InitializeComponent();
        _settings = TransferSettings.Load();
        EnableCheckBox.IsChecked = _settings.SpeedLimitEnabled;
        DownloadLimitBox.Text = _settings.DownloadLimitKiBs.ToString();
        UploadLimitBox.Text = _settings.UploadLimitKiBs.ToString();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(DownloadLimitBox.Text.Trim(), out int download) || download <= 0 ||
            !int.TryParse(UploadLimitBox.Text.Trim(), out int upload) || upload <= 0)
        {
            ErrorText.Text = "Enter a whole number greater than 0 for each limit.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        _settings.SpeedLimitEnabled = EnableCheckBox.IsChecked == true;
        _settings.DownloadLimitKiBs = download;
        _settings.UploadLimitKiBs = upload;
        TransferSettings.Save(_settings);
        DialogResult = true;
    }
}
