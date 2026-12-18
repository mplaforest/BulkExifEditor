using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace ExifBatchEditor.Remote;

public enum UploadItemState { Pending, Uploading, Paused, Done, Error, Canceled, Skipped }

// One row in the Upload Progress list (see MainWindow.xaml's UploadProgressListView) - one
// instance per file in the queue, each with its OWN progress bar, so multiple files
// uploading at once over parallel connections (see IRemoteFileClient.CloneAsync) update
// their own row instead of fighting over a single shared status line/bar. Lives for the
// item's whole time in the queue (not just one upload attempt) so Pause/Resume/Retry can
// all act on the same object instead of re-creating it.
public class UploadItem : INotifyPropertyChanged
{
    public string LocalPath { get; }
    public string RemoteDirectory { get; }
    public string FileName { get; }

    public UploadItem(string localPath, string remoteDirectory)
    {
        LocalPath = localPath;
        RemoteDirectory = remoteDirectory;
        FileName = Path.GetFileName(localPath);
    }

    private UploadItemState _state = UploadItemState.Pending;
    public UploadItemState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Status));
        }
    }

    public string? ErrorMessage { get; set; }

    // Display text for the Status column - derived from State (not a free-form string the
    // caller sets directly), so other code can reliably check "is this retryable"/"is this
    // done" via State instead of parsing status text.
    public string Status => State switch
    {
        UploadItemState.Pending => "Pending",
        UploadItemState.Uploading => "Uploading",
        UploadItemState.Paused => "Paused",
        UploadItemState.Done => "Done",
        UploadItemState.Error => $"Error: {ErrorMessage}",
        UploadItemState.Canceled => "Canceled",
        UploadItemState.Skipped => "Skipped",
        _ => "",
    };

    // Set the first (and only the first) time this item is dequeued for upload - guards
    // the name-conflict check (see UploadQueueManager.ResolveConflictAsync) so a file the
    // user already made a decision about doesn't get asked again on every Pause/Resume or
    // Retry Failed of the SAME item, only once per genuinely new file.
    public bool ConflictChecked { get; set; }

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
