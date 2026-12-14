using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ExifBatchEditor.Models;

// One file's card in the Find Duplicates panel - thumbnail + filename + a checkbox for
// the Delete Selected action.
public class DuplicateFileItem : INotifyPropertyChanged
{
    private const int ThumbnailPixelWidth = 200;

    public FileEntry Entry { get; }
    public string FilePath => Entry.FilePath;
    public string FileName => Entry.FileName;

    // Loaded at this larger size on demand (only for files that actually end up in a
    // duplicate group - a small subset of everything scanned), separate from FileEntry's
    // own small 48px list thumbnail.
    public BitmapSource? Thumbnail { get; }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public DuplicateFileItem(FileEntry entry)
    {
        Entry = entry;
        Thumbnail = entry.LoadPreview(ThumbnailPixelWidth);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
