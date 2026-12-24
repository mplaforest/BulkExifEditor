using System;
using System.IO;

namespace ExifBatchEditor;

// Where the Google Maps API key lives - read by InitMapAsync (MainWindow.xaml.cs), written
// by File>Map>Configure (MapConfigureWindow). Stored under AppData rather than next to the
// exe so saving a key through the UI never needs write access to a UAC-protected Program
// Files folder, and survives every reinstall/republish - same reasoning
// RemoteCredentialStore already established for saved FTP logins. A key dropped manually
// into the OLD location (MapAssets\GoogleMapsApiKey.txt next to the exe - the only way to
// set one before this menu existed) is still honored as a read-only fallback; Configure
// always writes to the new AppData location from here on.
public static class GoogleMapsApiKeyStore
{
    private static readonly string AppDataPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExifBatchEditor", "GoogleMapsApiKey.txt");

    private static string LegacyPath =>
        Path.Combine(AppContext.BaseDirectory, "MapAssets", "GoogleMapsApiKey.txt");

    public static string? TryRead()
    {
        if (File.Exists(AppDataPath)) return File.ReadAllText(AppDataPath).Trim();
        if (File.Exists(LegacyPath)) return File.ReadAllText(LegacyPath).Trim();
        return null;
    }

    public static void Save(string apiKey)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppDataPath)!);
        File.WriteAllText(AppDataPath, apiKey.Trim());
    }
}
