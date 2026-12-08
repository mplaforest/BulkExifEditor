namespace ExifBatchEditor.Remote;

// Thin display wrapper around RemoteEntry (plus the synthetic ".." parent-directory
// entry, which isn't a real server-reported entry) for binding in RemoteListBox.
public class RemoteEntryItem
{
    public required string Name { get; init; }
    public required bool IsDirectory { get; init; }
    public string Icon => IsDirectory ? "\U0001F4C1" : "\U0001F4C4"; // folder / page emoji

    public static RemoteEntryItem ParentDirectory() => new() { Name = "..", IsDirectory = true };

    public static RemoteEntryItem FromEntry(RemoteEntry entry) =>
        new() { Name = entry.Name, IsDirectory = entry.IsDirectory };
}
