using System.Collections.ObjectModel;

namespace ExifBatchEditor.Models;

// One row in the Find Duplicates panel - a group of files believed to be the same photo.
public class DuplicateGroupViewModel
{
    public ObservableCollection<DuplicateFileItem> Files { get; }

    public DuplicateGroupViewModel(IEnumerable<DuplicateFileItem> files) => Files = new(files);
}
