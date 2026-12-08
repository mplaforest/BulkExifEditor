namespace ExifBatchEditor.Remote;

// Thin display wrapper around RemoteEntry (plus the synthetic ".." parent-directory
// entry, which isn't a real server-reported entry) for binding in the remote browser's
// ListView/GridView (see MainWindow.xaml's RemoteListBox).
public class RemoteEntryItem
{
    public required string Name { get; init; }
    public required bool IsDirectory { get; init; }
    public long Size { get; init; }
    public DateTime? Modified { get; init; }
    public string Permissions { get; init; } = "";

    // The colored folder/page emoji (used by MainWindow.xaml's Icon cell template only for
    // the file glyph now - color emoji glyphs bake in their own fixed colors and ignore a
    // TextBlock's Foreground, so a monochrome "Segoe MDL2 Assets" glyph is used instead for
    // the folder icon, which CAN be recolored. This property is kept simple/unchanged for
    // the file case rather than split into two differently-typed properties.
    public string Icon => IsDirectory ? "\U0001F4C1" : "\U0001F4C4"; // folder / page emoji
    public bool IsFile => !IsDirectory;
    public string SizeText => IsDirectory ? "" : FormatSize(Size);
    public string TypeText => IsDirectory ? "Folder" : TypeFromName(Name);
    public string ModifiedText => Modified?.ToString("yyyy-MM-dd HH:mm") ?? "";
    public string PermissionsText => Permissions.Length == 0 ? "-" : Permissions;

    public static RemoteEntryItem ParentDirectory() => new() { Name = "..", IsDirectory = true };

    public static RemoteEntryItem FromEntry(RemoteEntry entry) => new()
    {
        Name = entry.Name,
        IsDirectory = entry.IsDirectory,
        Size = entry.Size,
        Modified = entry.Modified,
        Permissions = entry.Permissions,
    };

    private static string TypeFromName(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 || dot == name.Length - 1 ? "File" : name[(dot + 1)..].ToUpperInvariant();
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{size:0} {units[unit]}" : $"{size:0.#} {units[unit]}";
    }
}
