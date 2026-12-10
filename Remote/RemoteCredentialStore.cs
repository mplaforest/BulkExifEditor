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

    // Set via File>Book Marks - optional friendly name shown in the saved-logins dropdown
    // instead of the full "[FTP] user@host" identifier once assigned.
    public string Alias { get; set; } = "";

    // Set via File>Servers - the remote browser navigates here automatically right after
    // connecting with this saved login, instead of starting at "/" (same behavior as
    // Mark1Ftp's own Default Path field).
    public string DefaultPath { get; set; } = "";

    // The full "[FTP] user@host[:port]" identifier, regardless of whether an alias is set -
    // shown in the Servers/Book Marks window so a row is always identifiable even when
    // editing its alias.
    [JsonIgnore]
    public string FullIdentifier => $"[{(Protocol == RemoteProtocol.Sftp ? "SFTP" : "FTP")}] {Username}@{Host}" +
        (Port == (Protocol == RemoteProtocol.Sftp ? 22 : 21) ? "" : $":{Port}");

    // Shown in the saved-logins dropdown - not persisted, just a display convenience.
    [JsonIgnore]
    public string Label => string.IsNullOrWhiteSpace(Alias) ? FullIdentifier : Alias;
}

public static class RemoteCredentialStore
{
    // NOT next to the exe (AppContext.BaseDirectory) - that directory is exactly what
    // gets deleted and recreated by this project's own build→publish workflow (see
    // memory: "delete bin\Release fully, not overwrite, before every publish"), which was
    // silently wiping every saved login on the very next shipped version. A per-user
    // AppData folder survives republishes, reinstalls, and even uninstalling/reinstalling
    // the app entirely.
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExifBatchEditor", "FtpCredentials.json");

    // Order is "most recently used first" - SaveOrUpdate always moves the matching (or
    // new) entry to the front, so the saved-logins dropdown's default/top entry is
    // whichever server was connected to last, same convenience the old single-saved-
    // login version had before it became a list.
    public static List<SavedRemoteCredentials> LoadAll()
    {
        MigrateFromOldLocationIfNeeded();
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
    // the same protocol+host+port+username if one's already saved. defaultPath is only
    // passed from ServersWindow (which has a field for it) - omitting it (the normal
    // connect-login path) preserves whatever was already saved rather than blanking it.
    // Alias is always preserved from the matched entry regardless - there's no path that
    // should ever change it except File>Book Marks itself.
    public static void SaveOrUpdate(RemoteProtocol protocol, string host, int port, string username, string password, string? defaultPath = null)
    {
        var all = LoadAll();
        string encryptedBase64 = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));

        var existing = all.FirstOrDefault(c =>
            c.Protocol == protocol &&
            string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) &&
            c.Port == port &&
            string.Equals(c.Username, username, StringComparison.Ordinal));
        string alias = existing?.Alias ?? "";
        string resolvedDefaultPath = defaultPath ?? existing?.DefaultPath ?? "";
        if (existing != null) all.Remove(existing);

        all.Insert(0, new SavedRemoteCredentials
        {
            Protocol = protocol,
            Host = host,
            Port = port,
            Username = username,
            EncryptedPasswordBase64 = encryptedBase64,
            Alias = alias,
            DefaultPath = resolvedDefaultPath,
        });

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(all));
    }

    // Used by ServersWindow (File>Servers / File>Book Marks) to persist alias edits and
    // deletions made there in one shot, rather than needing a per-field update method.
    public static void SaveAll(List<SavedRemoteCredentials> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(all));
    }

    // One-time recovery for anything saved before the fix above moved this file out of
    // the exe's own (publish-wiped) directory - if the new location has nothing yet but
    // the old spot still does, copy it over once rather than silently losing it.
    private static void MigrateFromOldLocationIfNeeded()
    {
        if (File.Exists(FilePath)) return;
        string oldPath = Path.Combine(AppContext.BaseDirectory, "FtpCredentials.json");
        if (!File.Exists(oldPath)) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.Copy(oldPath, FilePath);
        }
        catch
        {
            // Best-effort - if this fails, LoadAll just returns empty as it always did.
        }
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
