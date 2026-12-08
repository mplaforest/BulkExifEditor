using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ExifBatchEditor.Remote;

// One row in the Upload Progress list (see MainWindow.xaml's UploadProgressListView) -
// one instance per file in a drag-drop batch, each with its OWN progress bar, so multiple
// files uploading at once over parallel connections (see IRemoteFileClient.CloneAsync)
// update their own row instead of fighting over a single shared status line/bar.
public class UploadItem : INotifyPropertyChanged
{
    public string FileName { get; }

    public UploadItem(string fileName) => FileName = fileName;

    private string _status = "Pending";
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
        }
    }

    private double _progressPercent;
    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            if (_progressPercent == value) return;
            _progressPercent = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
