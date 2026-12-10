using System.IO;
using System.Text.Json;

namespace ExifBatchEditor.Remote;

public class ConnectionLogEntry
{
    public DateTime Timestamp { get; set; }
    public RemoteProtocol Protocol { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";
    public bool Success { get; set; }
    public string Message { get; set; } = ""; // "Connected (encrypted)." on success, or the error text on failure.

    public string ProtocolLabel => Protocol == RemoteProtocol.Sftp ? "SFTP" : "FTP";
    public string ResultLabel => Success ? "OK" : "FAILED";
}

// Append-only record of every connect ATTEMPT (not just successful ones) - File>Transfer>
// Logs shows these so a failed login isn't just a status-bar message that scrolled away.
// Nothing sensitive is recorded here (no passwords), unlike RemoteCredentialStore.
public static class ConnectionLogStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExifBatchEditor", "ConnectionLog.json");

    // Oldest entries are dropped past this count so the file can't grow forever.
    private const int MaxEntries = 200;

    public static void Append(ConnectionLogEntry entry)
    {
        var all = Load();
        all.Insert(0, entry);
        if (all.Count > MaxEntries) all.RemoveRange(MaxEntries, all.Count - MaxEntries);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(all));
    }

    // Newest first.
    public static List<ConnectionLogEntry> Load()
    {
        if (!File.Exists(FilePath)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<ConnectionLogEntry>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public static void Clear()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }
}
