using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ExifBatchEditor.Models;

// One file's card in the Find Duplicates panel - thumbnail + filename + a checkbox for
// the Delete Selected action.
public class DuplicateFileItem : INotifyPropertyChanged
{
    private const int ThumbnailPixelWidth = 200;

    public string FilePath { get; }
    public string FileName { get; }

    // Loaded at this larger size on demand (only for files that actually end up in a
    // duplicate group - a small subset of everything scanned), separate from FileEntry's
    // own small 48px list thumbnail. Null when the file isn't something that can be
    // decoded as an image at all (Block Search's exact-content-hash match works on any
    // file type, not just photos) - the panel simply shows the filename text in that case,
    // same as it already does for any file whose thumbnail failed to load.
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

    // Quick Search: entry is already fully loaded (a successfully-opened photo, by
    // construction) - reuse it for the larger preview rather than re-decoding from disk.
    public DuplicateFileItem(FileEntry entry)
    {
        FilePath = entry.FilePath;
        FileName = entry.FileName;
        Thumbnail = entry.LoadPreview(ThumbnailPixelWidth);
    }

    // Block Search: a plain path, not necessarily a photo at all - FileEntry can't be
    // constructed for e.g. a PDF or video (its constructor requires ImageFile.FromFile to
    // succeed), so this decodes a thumbnail directly and simply ends up with Thumbnail
    // null for anything that isn't a decodable image.
    public DuplicateFileItem(string filePath)
    {
        FilePath = filePath;
        FileName = System.IO.Path.GetFileName(filePath);
        int orientation = FileEntry.TryGetOrientationFromPath(filePath);
        Thumbnail = FileEntry.TryLoadBitmap(filePath, ThumbnailPixelWidth, orientation);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
