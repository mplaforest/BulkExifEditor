using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExifBatchEditor.Remote;

public class SavedRemoteCredentials
{
    public RemoteProtocol Protocol { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";

    // Never plaintext - encrypted with Windows DPAPI (CurrentUser scope) so only this
    // Windows account on this machine can decrypt it. Still gitignored (see
    // RemoteCredentialStore.FilePath) since it's sensitive even encrypted, and a DPAPI
    // blob is useless without the matching account anyway so no point risking exposure.
    public string EncryptedPasswordBase64 { get; set; } = "";

    // Shown in the saved-logins dropdown - not persisted, just a display convenience.
    [JsonIgnore]
    public string Label => $"[{(Protocol == RemoteProtocol.Sftp ? "SFTP" : "FTP")}] {Username}@{Host}" +
        (Port == (Protocol == RemoteProtocol.Sftp ? 22 : 21) ? "" : $":{Port}");
}

public static class RemoteCredentialStore
{
    private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "FtpCredentials.json");

    // Order is "most recently used first" - SaveOrUpdate always moves the matching (or
    // new) entry to the front, so the saved-logins dropdown's default/top entry is
    // whichever server was connected to last, same convenience the old single-saved-
    // login version had before it became a list.
    public static List<SavedRemoteCredentials> LoadAll()
    {
        if (!File.Exists(FilePath)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<SavedRemoteCredentials>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch
        {
            return new();
        }
    }

    // Adds a new saved login, or updates (and moves to the front) the existing one for
    // the same protocol+host+port+username if one's already saved.
    public static void SaveOrUpdate(RemoteProtocol protocol, string host, int port, string username, string password)
    {
        var all = LoadAll();
        string encryptedBase64 = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));

        var existing = all.FirstOrDefault(c =>
            c.Protocol == protocol &&
            string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) &&
            c.Port == port &&
            string.Equals(c.Username, username, StringComparison.Ordinal));
        if (existing != null) all.Remove(existing);

        all.Insert(0, new SavedRemoteCredentials
        {
            Protocol = protocol,
            Host = host,
            Port = port,
            Username = username,
            EncryptedPasswordBase64 = encryptedBase64,
        });

        File.WriteAllText(FilePath, JsonSerializer.Serialize(all));
    }

    // Decrypts a saved entry's password, or null if it can't be decrypted (e.g. the file
    // was copied to a different machine/account - DPAPI blobs don't travel, so this just
    // means "re-enter the password" rather than a crash).
    public static string? TryDecryptPassword(SavedRemoteCredentials creds)
    {
        try
        {
            byte[] decrypted = ProtectedData.Unprotect(Convert.FromBase64String(creds.EncryptedPasswordBase64), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch
        {
            return null;
        }
    }
}
