using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
}

public static class RemoteCredentialStore
{
    private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "FtpCredentials.json");

    public static void Save(RemoteProtocol protocol, string host, int port, string username, string password)
    {
        byte[] encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
        var creds = new SavedRemoteCredentials
        {
            Protocol = protocol,
            Host = host,
            Port = port,
            Username = username,
            EncryptedPasswordBase64 = Convert.ToBase64String(encrypted),
        };
        File.WriteAllText(FilePath, JsonSerializer.Serialize(creds));
    }

    public static SavedRemoteCredentials? Load()
    {
        if (!File.Exists(FilePath)) return null;
        try
        {
            return JsonSerializer.Deserialize<SavedRemoteCredentials>(File.ReadAllText(FilePath));
        }
        catch
        {
            return null;
        }
    }

    // Decrypts the saved password, or null if there's nothing saved or it can't be
    // decrypted (e.g. the file was copied to a different machine/account - DPAPI blobs
    // don't travel, so this just means "re-enter the password" rather than a crash).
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
