using System.IO;
using System.Text.Json;

namespace ExifBatchEditor.Remote;

public enum TransferDataType
{
    Auto,
    Ascii,
    Binary,
}

public class TransferSettingsData
{
    public TransferDataType DataType { get; set; } = TransferDataType.Auto;
    public int ConcurrentTransfers { get; set; } = 4;
    public bool SpeedLimitEnabled { get; set; }
    public int UploadLimitKiBs { get; set; } = 100;
    public int DownloadLimitKiBs { get; set; } = 100;
}

// File>Transfer menu settings (Transfer Type, Concurrent Transfers, Speed limit) - same
// JSON-under-AppData pattern as RemoteCredentialStore, persisted immediately on change so
// they survive restarts.
public static class TransferSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExifBatchEditor", "TransferSettings.json");

    public static TransferSettingsData Load()
    {
        if (!File.Exists(FilePath)) return new();
        try
        {
            return JsonSerializer.Deserialize<TransferSettingsData>(File.ReadAllText(FilePath)) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public static void Save(TransferSettingsData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(data));
    }
}
